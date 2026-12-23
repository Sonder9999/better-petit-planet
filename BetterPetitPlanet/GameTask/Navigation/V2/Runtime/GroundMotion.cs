using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record GroundMotionOptions
{
    public TimeSpan FlowPollInterval { get; init; } = TimeSpan.FromMilliseconds(90);
    public TimeSpan SettleAfterPulse { get; init; } = TimeSpan.FromMilliseconds(20);
    public TimeSpan SettleAfterStop { get; init; } = TimeSpan.FromMilliseconds(25);
}

public sealed record GroundMotionResult(
    bool Completed,
    CollisionAssessment Assessment,
    TwinFrame FinalFrame,
    TwinFrame LastTrustedFrame,
    double HeldMs,
    bool PreTurnExecuted,
    bool InterruptedForTarget = false,
    bool PausedForFocus = false);

/// <summary>
/// Executes ground segments (Axis, Diagonal45, Stair, Face) through a single INavInput session,
/// synchronously streaming MotionEvents to INavigationDigitalTwin and monitoring optical-flow collisions.
/// </summary>
public sealed class GroundMotion
{
    private readonly INavInput _input;
    private readonly INavigationDigitalTwin _twin;
    private readonly ICaptureFrameSource? _frames;
    private readonly GroundFlowEstimator _flowEstimator;
    private readonly CollisionClassifier _classifier;
    private readonly GroundMotionOptions _options;
    private readonly Func<long> _clockMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public GroundMotion(
        INavInput input,
        INavigationDigitalTwin twin,
        ICaptureFrameSource? frames = null,
        GroundFlowEstimator? flowEstimator = null,
        CollisionClassifier? classifier = null,
        GroundMotionOptions? options = null,
        Func<long>? clockMs = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _twin = twin ?? throw new ArgumentNullException(nameof(twin));
        _frames = frames;
        _flowEstimator = flowEstimator ?? new GroundFlowEstimator();
        _classifier = classifier ?? new CollisionClassifier();
        _options = options ?? new GroundMotionOptions();
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _delayAsync = delayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
    }

    internal Action? OnMovement { get; set; }
    internal Func<Mat, bool>? MoveScanPredicate { get; set; }

    internal bool InputsReleased => _twin.Current.State.ActiveKeys == KeyMask.None &&
        (_input is not OwnedInputSession session || (!session.ReleaseFault && session.OwnedKeysCount == 0 &&
            session.OwnedButtonsCount == 0 && session.InFlightCount == 0));

    internal bool IsPausedForFocus => _input.IsPausedForFocus;

    internal async Task<bool> SettleAsync(CancellationToken ct)
    {
        // PressAsync leases release individual keys. ReleaseAsync would shut down the entire session.
        if (!InputsReleased || _twin.Current.State.SpeedMps != 0) return false;
        if (_twin.Current.Phase == MotionPhase.Idle) return true;
        if (_twin.Current.Phase is not (MotionPhase.Blocked or MotionPhase.Sliding or MotionPhase.Landing))
            return false;
        if (_options.SettleAfterStop > TimeSpan.Zero)
            await _delayAsync(_options.SettleAfterStop, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!InputsReleased) return false;
        ApplyTwin(MotionEventKind.Settled, KeyMask.None, NextMonoMs());
        return _twin.Current.Phase == MotionPhase.Idle;
    }

    public Task<GroundMotionResult> ExecuteSegmentAsync(RouteSegment segment, CancellationToken ct) =>
        ExecuteSegmentAsync(segment, ct, allowMoveScan: true);

    internal async Task<GroundMotionResult> ExecuteSegmentAsync(RouteSegment segment, CancellationToken ct, bool allowMoveScan)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (_input.Mode != InputMode.World)
            _input.Mode = InputMode.World;

        var startFrame = _twin.Current;
        var lastTrusted = startFrame;
        segment = segment with { Keys = ViewDirection.ForSegment(segment, startFrame.State.CameraYawDeg) };

        if (segment.Kind == SegmentKind.Face)
        {
            bool pulsed = await ExecuteTurnPulseIfNeededAsync(segment.Keys, segment.HoldMs, ct).ConfigureAwait(false);
            var end = _twin.Current;
            return new GroundMotionResult(
                Completed: true,
                Assessment: FreeAssessment("FacePulse"),
                FinalFrame: end,
                LastTrustedFrame: end,
                HeldMs: pulsed ? segment.HoldMs : 0,
                PreTurnExecuted: pulsed);
        }

        if (segment.Kind is not (SegmentKind.Axis or SegmentKind.Diagonal45 or SegmentKind.Stair))
            throw new ArgumentException($"Unsupported ground segment kind: {segment.Kind}", nameof(segment));

        bool preTurned = false;
        if (segment.PreTurnMs > 0)
        {
            KeyMask dirOnly = segment.Keys & MotionModel.Directions;
            preTurned = await ExecuteTurnPulseIfNeededAsync(dirOnly, segment.PreTurnMs, ct).ConfigureAwait(false);
            lastTrusted = _twin.Current;
        }

        double plannedHeading = MotionModel.Heading(segment.Keys, _twin.Current.State.CameraYawDeg);
        double targetHoldMs = Math.Max(0, segment.HoldMs);
        if (targetHoldMs <= 0)
        {
            return new GroundMotionResult(true, FreeAssessment("ZeroHold"), _twin.Current, lastTrusted, 0, preTurned);
        }

        _classifier.Reset();
        var latestAssessment = FreeAssessment("Started");
        bool collided = false;
        bool interruptedForTarget = false;
        bool pausedForFocus = false;
        bool moveScanTooSlow = false;
        long downMs = NextMonoMs();
        long upMs = downMs;
        long lastMoveScanMs = downMs;
        Mat? prevImage = null;
        long prevCaptureMs = downMs;

        try
        {
            if (_input.IsPausedForFocus)
                await _input.WaitForFocusAsync(ct).ConfigureAwait(false);
            if (_frames is not null)
            {
                using var initial = await _frames.CaptureAsync(ct).ConfigureAwait(false);
                if (initial is not null && !initial.Image.Empty())
                {
                    prevImage = initial.Image.Clone();
                    prevCaptureMs = initial.CaptureEndMs;
                }
            }

            await using (var lease = await _input.PressAsync(segment.Keys, ct).ConfigureAwait(false))
            {
                downMs = NextMonoMs();
                ApplyTwin(MotionEventKind.Down, segment.Keys, downMs);

                long deadlineMs = downMs + (long)Math.Ceiling(targetHoldMs);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_input.IsPausedForFocus)
                    {
                        pausedForFocus = true;
                        break;
                    }
                    long now = NextMonoMs();
                    long remainingMs = deadlineMs - now;
                    if (remainingMs <= 0) break;

                    long stepMs = _frames is not null
                        ? Math.Min(remainingMs, Math.Max(15, (long)_options.FlowPollInterval.TotalMilliseconds))
                        : remainingMs;

                    await _delayAsync(TimeSpan.FromMilliseconds(stepMs), ct).ConfigureAwait(false);
                    if (_input.IsPausedForFocus)
                    {
                        pausedForFocus = true;
                        break;
                    }

                    now = NextMonoMs();
                    ApplyTwin(MotionEventKind.Tick, KeyMask.None, now);

                    // Never start a potentially slow capture+optical-flow pass when close to the hold deadline,
                    // otherwise capture latency (e.g. Win10 PrintWindow fallback) causes 2-3x movement overshoot.
                    if (_frames is not null && (deadlineMs - now) >= 150)
                    {
                        using var currentFrame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
                        if (currentFrame is not null && !currentFrame.Image.Empty())
                        {
                            double elapsedSec = (now - downMs) / 1000.0;
                            if (prevImage is not null)
                            {
                                long intervalMs = currentFrame.CaptureEndMs - prevCaptureMs;
                                if (intervalMs < 15) continue;
                                double dtSec = intervalMs / 1000.0;
                                var obs = _flowEstimator.Estimate(
                                    prevImage,
                                    currentFrame.Image,
                                    dtSec,
                                    plannedHeading,
                                    _twin.Current.State.CameraYawDeg,
                                    suppressed: false);

                                latestAssessment = _classifier.Observe(obs, elapsedSec, suppressed: false);
                                // Transient low-flow samples still report Free while a contact is being confirmed.
                                if (latestAssessment.State == CollisionState.Free && latestAssessment.ConsecutiveLowFlow == 0)
                                {
                                    lastTrusted = _twin.Current;
                                    if (obs.IsKnown && obs.ForwardNormPerSec > 0) OnMovement?.Invoke();
                                }
                                else if (latestAssessment.State is CollisionState.WallStop or CollisionState.Slide or CollisionState.Stuck)
                                {
                                    collided = true;
                                    break;
                                }
                            }

                            if (allowMoveScan && segment.Kind != SegmentKind.Stair && !moveScanTooSlow &&
                                MoveScanPredicate is { } moveScan &&
                                elapsedSec >= 0.10 &&
                                (deadlineMs - NextMonoMs()) >= 120 &&
                                now - lastMoveScanMs >= 80)
                            {
                                lastMoveScanMs = now;
                                long scanBeforeMs = NextMonoMs();
                                bool hit = moveScan(currentFrame.Image);
                                long scanAfterMs = NextMonoMs();
                                if (scanAfterMs - scanBeforeMs > 200)
                                    moveScanTooSlow = true;
                                if (hit)
                                {
                                    interruptedForTarget = true;
                                    break;
                                }
                                if (scanAfterMs >= deadlineMs)
                                    break;
                            }

                            prevImage?.Dispose();
                            prevImage = currentFrame.Image.Clone();
                            prevCaptureMs = currentFrame.CaptureEndMs;
                        }
                    }
                    else
                    {
                        lastTrusted = _twin.Current;
                    }
                }
            }

            upMs = NextMonoMs();
            CellId? stairExit = segment.Kind == SegmentKind.Stair && !segment.Edges.IsDefaultOrEmpty &&
                !collided && !interruptedForTarget && !pausedForFocus ? segment.Edges[^1].To : null;
            ApplyTwin(MotionEventKind.Up, segment.Keys, upMs, landing: stairExit);

            if (pausedForFocus)
            {
                await _input.WaitForFocusAsync(ct).ConfigureAwait(false);
                return new GroundMotionResult(
                    Completed: false,
                    Assessment: latestAssessment,
                    FinalFrame: _twin.Current,
                    LastTrustedFrame: _twin.Current,
                    HeldMs: Math.Max(0, upMs - downMs),
                    PreTurnExecuted: preTurned,
                    InterruptedForTarget: false,
                    PausedForFocus: true);
            }

            if (collided)
            {
                var cur = _twin.Current;
                var contact = CollisionClassifier.BuildContactEvent(cur.Seq + 1, NextMonoMs(), latestAssessment);
                _twin.Apply(contact);
            }
            else if (_options.SettleAfterStop > TimeSpan.Zero)
            {
                await _delayAsync(_options.SettleAfterStop, ct).ConfigureAwait(false);
                lastTrusted = _twin.Current;
            }

            return new GroundMotionResult(
                Completed: !collided,
                Assessment: latestAssessment,
                FinalFrame: _twin.Current,
                LastTrustedFrame: lastTrusted,
                HeldMs: Math.Max(0, upMs - downMs),
                PreTurnExecuted: preTurned,
                InterruptedForTarget: interruptedForTarget,
                PausedForFocus: false);
        }
        finally
        {
            prevImage?.Dispose();
            // The lease above has already released physical keys when a travel deadline fires.
            if (ct.IsCancellationRequested && (_twin.Current.State.ActiveKeys & segment.Keys) != 0)
                ApplyTwin(MotionEventKind.Up, segment.Keys, NextMonoMs());
        }
    }

    // Short, already aligned interaction steps must release on time, without a capture in the hold.
    internal async Task NudgeAsync(KeyMask keys, int milliseconds, CancellationToken ct)
    {
        if (!InputsReleased || !_twin.Current.PositionValid ||
            Math.Abs(NavMath.Wrap180(MotionModel.Heading(keys, _twin.Current.State.CameraYawDeg)
                - _twin.Current.State.BodyYawDeg)) > MotionProfile.TurnToleranceDeg)
            throw new InvalidOperationException("Interaction step requires an aligned, stationary pose.");

        await using (await _input.PressAsync(keys, ct).ConfigureAwait(false))
        {
            ApplyTwin(MotionEventKind.Down, keys, NextMonoMs());
            try { await _delayAsync(TimeSpan.FromMilliseconds(milliseconds), ct).ConfigureAwait(false); }
            finally { ApplyTwin(MotionEventKind.Up, keys, NextMonoMs()); }
        }
        await _delayAsync(_options.SettleAfterPulse, ct).ConfigureAwait(false);
    }

    public async Task<bool> ExecuteTurnPulseIfNeededAsync(KeyMask directionKeys, double pulseMs, CancellationToken ct)
    {
        KeyMask dirOnly = directionKeys & MotionModel.Directions;
        if (dirOnly == KeyMask.None) return false;

        var current = _twin.Current;
        if (!current.PositionValid || !current.BodyKnown || !current.NorthTrusted)
            throw new InvalidOperationException("Unanchored turn.");
        double targetHeading = MotionModel.Heading(dirOnly, current.State.CameraYawDeg);
        double delta = Math.Abs(NavMath.Wrap180(targetHeading - current.State.BodyYawDeg));
        if (delta <= MotionProfile.TurnToleranceDeg)
            return false;
        if (!MotionModel.IsPulseAngle(delta))
            throw new InvalidOperationException("Unverified stationary turn.");

        double clampedMs = Math.Clamp(pulseMs, MotionProfile.PulseMinMs, MotionProfile.PulseMaxMs);
        long down;
        await using (await _input.PressAsync(dirOnly, ct).ConfigureAwait(false))
        {
            down = NextMonoMs();
            await _delayAsync(TimeSpan.FromMilliseconds(clampedMs), ct).ConfigureAwait(false);
        }
        // Commit only a completed pulse. A normal Down would start direct-turn integration.
        long up = Math.Max(down + (long)Math.Round(clampedMs), NextMonoMs());
        long reportedPulseMs = (long)Math.Clamp(up - down, MotionProfile.PulseMinMs, MotionProfile.PulseMaxMs);
        ApplyTwin(MotionEventKind.TurnPulse, dirOnly, up, reportedPulseMs);

        if (_options.SettleAfterPulse > TimeSpan.Zero)
            await _delayAsync(_options.SettleAfterPulse, ct).ConfigureAwait(false);

        return true;
    }

    private TwinFrame ApplyTwin(MotionEventKind kind, KeyMask keys, long monoMs, long pulseMs = 0, CellId? landing = null)
    {
        var cur = _twin.Current;
        long ts = Math.Max(cur.MonoMs, monoMs);
        return _twin.Apply(new MotionEvent(cur.Seq + 1, ts, kind, keys, 0, 0, 0, InWorld: true)
        {
            Mode = InputMode.World, PulseMs = pulseMs, Landing = landing
        });
    }

    private long NextMonoMs() => Math.Max(_twin.Current.MonoMs, _clockMs());

    private static CollisionAssessment FreeAssessment(string evidence) =>
        new(CollisionState.Free, 1.0, 0, 0, null, 0, 0, 0, 0, evidence);
}
