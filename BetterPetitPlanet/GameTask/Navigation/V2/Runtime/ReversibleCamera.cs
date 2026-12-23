using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record CameraReceipt(
    long Id,
    double BeforeDeg,
    ImmutableArray<int> SentDx,
    string ProfileId,
    double RequestedDeg = 0,
    bool Completed = true)
{
    public int NetDx => SentDx.IsDefaultOrEmpty ? 0 : SentDx.Sum();
}

/// <summary>
/// Stack-disciplined reversible horizontal camera controller (Phase 0.2C).
/// Splits turns into calibrated per-step batches with remainder on the tail step,
/// updates the digital twin strictly from delivered dx, and never counter-rotates on cancellation.
/// </summary>
public sealed class ReversibleCamera
{
    private readonly FishingRunTelemetry? _telemetry;
    private readonly INavInput _input;
    private readonly INavigationDigitalTwin? _twin;
    private readonly Func<long> _clockMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly TimeSpan _settleDelay;
    private readonly IFrameStabilityProbe? _stabilityProbe;
    private readonly Stack<CameraReceipt> _stack = new();
    private long _nextReceiptId;
    private double _twinDxRemainder;

    public bool NorthTrusted { get; private set; } = true;
    public int PendingDepth => _stack.Count;
    internal double YawIntervalMs => _input.Profile.YawIntervalMs;
    public int CumulativeNetDx { get; private set; }
    public IReadOnlyList<CameraReceipt> PendingReceipts => _stack.ToArray();

    public ReversibleCamera(
        INavInput input,
        INavigationDigitalTwin? twin = null,
        TimeSpan? settleDelay = null,
        Func<long>? clockMs = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        FishingRunTelemetry? telemetry = null,
        IFrameStabilityProbe? stabilityProbe = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _twin = twin;
        _telemetry = telemetry;
        _stabilityProbe = stabilityProbe;
        _settleDelay = settleDelay ?? TimeSpan.FromMilliseconds(new Core.Config.NavigationConfig().CameraSettleMaxMs);
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _delayAsync = delayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
    }

    public void MarkNorthTrusted() => NorthTrusted = true;

    public static ImmutableArray<int> PlanSteps(double deltaDeg, NormalizedViewport viewport, ScreenMetricProfile profile)
    {
        if (!double.IsFinite(deltaDeg))
            throw new ArgumentOutOfRangeException(nameof(deltaDeg));
        if (!viewport.IsValid)
            throw new ArgumentException("Viewport is invalid.", nameof(viewport));
        if (profile is null)
            throw new ArgumentNullException(nameof(profile));

        int totalDx = (int)Math.Round(deltaDeg * profile.DxPerWidthPerDeg * viewport.Width * profile.YawSign);
        if (totalDx == 0) return ImmutableArray<int>.Empty;

        int maxStep = Math.Max(1, (int)Math.Round(Math.Abs(profile.StepDxPerWidth) * viewport.Width));
        int sign = Math.Sign(totalDx);
        int remaining = Math.Abs(totalDx);
        var builder = ImmutableArray.CreateBuilder<int>((remaining + maxStep - 1) / maxStep);
        while (remaining > 0)
        {
            int chunk = Math.Min(maxStep, remaining);
            builder.Add(sign * chunk);
            remaining -= chunk;
        }
        return builder.ToImmutable();
    }

    public async Task<CameraReceipt> TurnAsync(double deltaDeg, CancellationToken ct)
    {
        EnsureStationaryWorldMode();
        var steps = PlanSteps(deltaDeg, _input.Viewport, _input.Profile);
        double beforeDeg = _twin?.Current.State.CameraOffsetFromNorthDeg ?? 0;
        long id = Interlocked.Increment(ref _nextReceiptId);

        if (steps.IsEmpty)
        {
            var empty = new CameraReceipt(id, beforeDeg, ImmutableArray<int>.Empty, _input.Profile.Id, deltaDeg, Completed: true);
            _stack.Push(empty);
            return empty;
        }

        var (sent, completed) = await ExecuteStepsAsync(steps, ct).ConfigureAwait(false);
        var receipt = new CameraReceipt(id, beforeDeg, sent, _input.Profile.Id, deltaDeg, completed);

        if (!completed)
        {
            InvalidateNorth();
            throw new OperationCanceledException("Camera turn interrupted; NorthTrusted invalidated without counter-rotation.");
        }

        _stack.Push(receipt);
        return receipt;
    }

    internal async Task<CameraReceipt> TurnContinuousAsync(double deltaDeg, CancellationToken ct)
    {
        if (PendingDepth != 0) throw new InvalidOperationException("Continuous view inside reversible turn.");
        var receipt = await TurnAsync(deltaDeg, ct).ConfigureAwait(false);
        _stack.Pop();
        return receipt;
    }

    public async Task<CameraReceipt> RestoreAsync(CameraReceipt receipt, CancellationToken ct)
    {
        if (receipt is null) throw new ArgumentNullException(nameof(receipt));
        EnsureStationaryWorldMode();

        if (_stack.Count == 0 || _stack.Peek().Id != receipt.Id)
            throw new InvalidOperationException("Camera restore must follow strict LIFO stack order.");

        double beforeDeg = _twin?.Current.State.CameraOffsetFromNorthDeg ?? 0;
        var reverseSteps = receipt.SentDx.IsDefaultOrEmpty
            ? ImmutableArray<int>.Empty
            : receipt.SentDx.Reverse().Select(dx => -dx).ToImmutableArray();

        var (sent, completed) = await ExecuteStepsAsync(reverseSteps, ct).ConfigureAwait(false);
        var restoreReceipt = new CameraReceipt(
            Interlocked.Increment(ref _nextReceiptId),
            beforeDeg,
            sent,
            receipt.ProfileId,
            -receipt.RequestedDeg,
            completed);

        if (!completed)
        {
            InvalidateNorth();
            throw new OperationCanceledException("Camera restore interrupted; NorthTrusted invalidated without counter-rotation.");
        }

        _stack.Pop();
        return restoreReceipt;
    }

    public Task RestoreAllAsync(CancellationToken ct) => RestoreToDepthAsync(0, ct);

    internal async Task RestoreToDepthAsync(int depth, CancellationToken ct)
    {
        while (_stack.Count > depth)
            await RestoreAsync(_stack.Peek(), ct).ConfigureAwait(false);
    }

    public async Task<CameraReceipt?> RestoreToNorthShortestAsync(CancellationToken ct)
    {
        if (_stack.Count == 0) return null;
        EnsureStationaryWorldMode();

        double beforeDeg = _twin?.Current.State.CameraOffsetFromNorthDeg ?? 0;
        double delta = NavMath.Wrap180(-beforeDeg);
        var steps = Math.Abs(delta) <= 1e-3
            ? ImmutableArray<int>.Empty
            : PlanSteps(delta, _input.Viewport, _input.Profile);
        if (steps.IsEmpty)
        {
            _stack.Clear();
            return null;
        }

        var (sent, completed) = await ExecuteStepsAsync(steps, ct).ConfigureAwait(false);
        var receipt = new CameraReceipt(
            Interlocked.Increment(ref _nextReceiptId),
            beforeDeg,
            sent,
            _input.Profile.Id,
            delta,
            completed);

        if (!completed)
        {
            InvalidateNorth();
            throw new OperationCanceledException("Camera restore interrupted; NorthTrusted invalidated without counter-rotation.");
        }

        _stack.Clear();
        return receipt;
    }

    private async Task<(ImmutableArray<int> Sent, bool Completed)> ExecuteStepsAsync(ImmutableArray<int> steps, CancellationToken ct)
    {
        using var turning = steps.IsEmpty ? null : _telemetry?.Measure(FishingActivity.Turn);
        var sent = ImmutableArray.CreateBuilder<int>(steps.Length);
        var interval = TimeSpan.FromMilliseconds(Math.Max(0, _input.Profile.YawIntervalMs));
        double width = _input.Viewport.Width;

        for (int i = 0; i < steps.Length; i++)
        {
            if (ct.IsCancellationRequested)
                return (sent.ToImmutable(), false);

            int delivered;
            try
            {
                delivered = await _input.MoveRelativeAsync(steps[i] / width, 0, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (sent.ToImmutable(), false);
            }

            if (delivered == 0)
                return (sent.ToImmutable(), false);

            sent.Add(delivered);
            CumulativeNetDx += delivered;
            ApplyCameraDxToTwin(delivered);

            if (i + 1 < steps.Length && interval > TimeSpan.Zero)
            {
                try
                {
                    await _delayAsync(interval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return (sent.ToImmutable(), false);
                }
            }
        }

        if (!steps.IsEmpty && _settleDelay > TimeSpan.Zero)
        {
            try
            {
                using var settling = _telemetry?.Measure(FishingActivity.Settle);
                await WaitForSettleAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (sent.ToImmutable(), false);
            }
        }

        return (sent.ToImmutable(), true);
    }

    private async Task WaitForSettleAsync(CancellationToken ct)
    {
        if (_stabilityProbe is null)
        {
            await _delayAsync(_settleDelay, ct).ConfigureAwait(false);
            return;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_settleDelay);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await _stabilityProbe.WaitUntilStableAsync(budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Serilog.Log.Warning(ex, "Camera stability probe failed, waiting for remaining settle interval");
            var remaining = _settleDelay - System.Diagnostics.Stopwatch.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero) await _delayAsync(remaining, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void EnsureStationaryWorldMode()
    {
        if (_input.Mode != InputMode.World)
            throw new InvalidOperationException($"ReversibleCamera requires World mode, but current mode is {_input.Mode}.");
        if (_twin is not null)
        {
            var frame = _twin.Current;
            if ((frame.State.ActiveKeys & MotionModel.Directions) != 0 || frame.Phase == MotionPhase.Jumping)
                throw new InvalidOperationException("ReversibleCamera requires a stationary character.");
        }
    }

    private void ApplyCameraDxToTwin(int deliveredDx)
    {
        if (_twin is null) return;
        double scale = _input.Viewport.Width > 0 && _input.Profile.BaseWidth > 0
            ? (double)_input.Profile.BaseWidth / _input.Viewport.Width
            : 1.0;
        double exact = deliveredDx * scale + _twinDxRemainder;
        int normalizedDx = (int)Math.Round(exact, MidpointRounding.AwayFromZero);
        _twinDxRemainder = exact - normalizedDx;
        if (normalizedDx == 0) return;

        var current = _twin.Current;
        long now = Math.Max(current.MonoMs, _clockMs());
        _twin.Apply(new MotionEvent(current.Seq + 1, now, MotionEventKind.CameraDx, KeyMask.None, normalizedDx, 0, 0, InWorld: true)
        {
            Mode = InputMode.World
        });
    }

    private void InvalidateNorth()
    {
        NorthTrusted = false;
        _twinDxRemainder = 0;
        if (_twin is null) return;
        var current = _twin.Current;
        long now = Math.Max(current.MonoMs, _clockMs());
        _twin.Apply(new MotionEvent(current.Seq + 1, now, MotionEventKind.Reset, KeyMask.None, 0, 0, 0, InWorld: true)
        {
            Mode = InputMode.World
        });
    }
}
