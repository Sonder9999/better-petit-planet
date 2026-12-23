using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Runtime;

public sealed record StepSequenceOptions
{
    public static readonly UvRect DefaultPromptSearchROI = new(0.89844, 0.54167, 1.0, 0.73611);
    public static readonly UvRect DefaultPromptTemplateROI = new(0.93594, 0.61111, 0.97344, 0.70694);

    public UvRect PromptSearchROI { get; init; } = DefaultPromptSearchROI;
    public UvRect PromptTemplateROI { get; init; } = DefaultPromptTemplateROI;
    public int ReferenceWidth { get; init; } = 2560;
    public int ReferenceHeight { get; init; } = 1440;
    public double PromptLitThreshold { get; init; } = 0.79;
    public double PromptDarkThreshold { get; init; } = 0.45;
    public double InitialMinElapsedSeconds { get; init; } = 0.68;
    public double SecondJumpMinIntervalSeconds { get; init; } = 0.95;
    public double SpaceHoldMs { get; init; } = 65.0;
    public double PostSecondJumpHoldSeconds { get; init; } = 0.45;
    public double PostSingleJumpHoldSeconds { get; init; } = 0.45;
    public double JumpAnimationSeconds { get; init; } = 0.95;
    public double ApproachTimeoutSeconds { get; init; } = 2.60;
    public double DarkConfirmTimeoutSeconds { get; init; } = 0.80;
    public double RelitTimeoutSeconds { get; init; } = 2.20;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(45);
    public bool RequireColorPreScreen { get; init; } = true;
}

public sealed record StepJumpTriggerRecord(
    int StepIndex,
    double PromptScore,
    long DownMs,
    long UpMs,
    bool DisappearedConfirmed,
    long? DisappearedAtMs,
    bool RelitConfirmed);

public sealed record StepSequenceResult(
    bool Succeeded,
    string? FailureCode,
    int ExpectedSteps,
    int ExecutedSteps,
    ImmutableArray<StepJumpTriggerRecord> Triggers,
    int MapOpens,
    string Evidence);

/// <summary>
/// Space jump prompt detector using gold-ring color pre-screen plus optional template matching.
/// </summary>
public sealed class SpacePromptDetector : IDisposable
{
    private readonly StepSequenceOptions _options;
    private readonly Mat? _templateBGR;
    private readonly bool _ownsTemplate;

    public SpacePromptDetector(Mat? templateBGR = null, StepSequenceOptions? options = null, bool ownsTemplate = false)
    {
        _options = options ?? new StepSequenceOptions();
        _templateBGR = templateBGR;
        _ownsTemplate = ownsTemplate;
    }

    public double MatchScore(Mat frameBGR, out Uv matchedCenter)
    {
        matchedCenter = default;
        if (frameBGR is null || frameBGR.Empty()) return -1;
        if (!NavMath.TryPixelRect(frameBGR.Width, frameBGR.Height, _options.PromptSearchROI, out var searchRect))
            return -1;

        using var roi = new Mat(frameBGR, searchRect);
        if (_options.RequireColorPreScreen && !PassesGoldRingColorPreScreen(roi))
            return 0.0;

        if (_templateBGR is null || _templateBGR.Empty())
            return ComputeHeuristicGoldPromptScore(roi);

        double scaleX = frameBGR.Width / (double)_options.ReferenceWidth;
        double scaleY = frameBGR.Height / (double)_options.ReferenceHeight;
        int targetW = Math.Max(8, (int)Math.Round(_templateBGR.Width * scaleX));
        int targetH = Math.Max(8, (int)Math.Round(_templateBGR.Height * scaleY));

        Mat tpl = _templateBGR;
        bool disposeTpl = false;
        if (targetW != _templateBGR.Width || targetH != _templateBGR.Height)
        {
            tpl = new Mat();
            Cv2.Resize(_templateBGR, tpl, new Size(targetW, targetH), 0, 0, InterpolationFlags.Area);
            disposeTpl = true;
        }

        try
        {
            if (tpl.Width > roi.Width || tpl.Height > roi.Height)
                return -1;
            using var res = new Mat();
            Cv2.MatchTemplate(roi, tpl, res, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point loc);
            if (!double.IsFinite(maxVal)) return -1;
            matchedCenter = new Uv(
                (searchRect.X + loc.X + tpl.Width * 0.5) / frameBGR.Width,
                (searchRect.Y + loc.Y + tpl.Height * 0.5) / frameBGR.Height);
            return maxVal;
        }
        finally
        {
            if (disposeTpl) tpl.Dispose();
        }
    }

    private static bool PassesGoldRingColorPreScreen(Mat roiBGR)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(roiBGR, hsv, ColorConversionCodes.BGR2HSV);
        using var goldMask = new Mat();
        Cv2.InRange(hsv, new Scalar(15, 95, 110), new Scalar(36, 255, 255), goldMask);
        double goldRatio = Cv2.CountNonZero(goldMask) / (double)Math.Max(1, roiBGR.Width * roiBGR.Height);
        return goldRatio >= 0.008;
    }

    private static double ComputeHeuristicGoldPromptScore(Mat roiBGR)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(roiBGR, hsv, ColorConversionCodes.BGR2HSV);
        using var goldMask = new Mat();
        Cv2.InRange(hsv, new Scalar(16, 115, 130), new Scalar(34, 255, 255), goldMask);
        using var brightMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 195), new Scalar(180, 55, 255), brightMask);

        double area = Math.Max(1, roiBGR.Width * roiBGR.Height);
        double gold = Cv2.CountNonZero(goldMask) / area;
        double bright = Cv2.CountNonZero(brightMask) / area;
        if (gold < 0.015 || bright < 0.005) return 0.1;
        return Math.Clamp(0.55 + Math.Min(0.40, gold * 4.0), 0, 0.95);
    }

    public void Dispose()
    {
        if (_ownsTemplate) _templateBGR?.Dispose();
    }
}

/// <summary>
/// Executes SingleStep and continuous DoubleStep ledge-jump sequences with zero M-map opens.
/// </summary>
public sealed class StepSequenceExecutor
{
    private readonly INavInput _input;
    private readonly INavFrameSource _frames;
    private readonly SpacePromptDetector _detector;
    private readonly INavigationDigitalTwin? _twin;
    private readonly StepSequenceOptions _options;
    private readonly Func<long> _clockMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public StepSequenceExecutor(
        INavInput input,
        INavFrameSource frames,
        SpacePromptDetector detector,
        INavigationDigitalTwin? twin = null,
        StepSequenceOptions? options = null,
        Func<long>? clockMs = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _twin = twin;
        _options = options ?? new StepSequenceOptions();
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _delayAsync = delayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
    }

    public async Task<StepSequenceResult> ExecuteSegmentAsync(RouteSegment segment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (segment.Kind is not (SegmentKind.SingleStep or SegmentKind.DoubleStep))
            throw new ArgumentException($"Unsupported step segment kind: {segment.Kind}", nameof(segment));

        KeyMask keys = _twin is null ? segment.Keys : ViewDirection.ForSegment(segment, _twin.Current.State.CameraYawDeg);
        KeyMask moveKey = keys & MotionModel.Directions;
        if (segment.PreTurnMs > 0)
        {
            if (_twin is null || moveKey == KeyMask.None)
                throw new InvalidOperationException("Step pre-turn requires a twin and direction.");
            _input.Mode = InputMode.World;
            var ground = new GroundMotion(_input, _twin, clockMs: _clockMs, delayAsync: _delayAsync);
            await ground.ExecuteTurnPulseIfNeededAsync(moveKey, segment.PreTurnMs, ct).ConfigureAwait(false);
        }
        int expectedSteps = segment.Kind == SegmentKind.DoubleStep ? 2 : 1;
        try { return await ExecuteAsync(moveKey, expectedSteps, segment.Edges, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (_twin is not null && (_twin.Current.State.ActiveKeys & moveKey) != 0)
                ApplyTwin(MotionEventKind.Up, moveKey, NowMs());
            if (_twin?.Current.Phase == MotionPhase.Jumping)
                ApplyTwin(MotionEventKind.Contact, KeyMask.None, NowMs());
            throw;
        }
    }

    public async Task<StepSequenceResult> ExecuteAsync(
        KeyMask moveDirection,
        int expectedSteps,
        ImmutableArray<NavEdge> edges,
        CancellationToken ct)
    {
        if (expectedSteps is < 1 or > 2)
            throw new ArgumentOutOfRangeException(nameof(expectedSteps), "Only 1 or 2 steps are supported.");
        KeyMask dirOnly = moveDirection & MotionModel.Directions;
        _ = MotionModel.Heading(dirOnly, _twin?.Current.State.CameraYawDeg ?? 0);

        _input.Mode = InputMode.World;
        var triggers = new List<StepJumpTriggerRecord>(expectedSteps);
        long startMs = NowMs();

        long? firstPressMs = null;
        bool darkSinceLastPress = false;
        int firedCount = 0;

        await using (await _input.PressAsync(dirOnly, ct).ConfigureAwait(false))
        {
            ApplyTwin(MotionEventKind.Down, dirOnly, NowMs());

            double totalTimeoutSec = _options.ApproachTimeoutSeconds +
                                     (expectedSteps == 2 ? _options.RelitTimeoutSeconds : 0) +
                                     _options.DarkConfirmTimeoutSeconds +
                                     _options.PostSecondJumpHoldSeconds + 1.0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
                if (frame is null)
                {
                    if (firedCount == expectedSteps && darkSinceLastPress)
                        break;
                    return Fail(expectedSteps, triggers, edges, "CaptureEnded", $"framesExhausted:fired={firedCount}");
                }

                long sampleMs = Math.Max(startMs, Math.Max(frame.CaptureEndMs, NowMs()));
                double elapsedSec = (sampleMs - startMs) / 1000.0;
                double score = _detector.MatchScore(frame.Image, out _);

                if (firedCount > 0 && !darkSinceLastPress && score < _options.PromptDarkThreshold)
                {
                    darkSinceLastPress = true;
                    var last = triggers[^1];
                    triggers[^1] = last with { DisappearedConfirmed = true, DisappearedAtMs = sampleMs };
                }

                bool canFireFirst = firedCount == 0 &&
                                    score > _options.PromptLitThreshold &&
                                    elapsedSec >= _options.InitialMinElapsedSeconds;

                bool canFireSecond = expectedSteps == 2 &&
                                     firedCount == 1 &&
                                     darkSinceLastPress &&
                                     firstPressMs.HasValue &&
                                     (sampleMs - firstPressMs.Value) / 1000.0 >= _options.SecondJumpMinIntervalSeconds &&
                                     score > _options.PromptLitThreshold;

                if (canFireFirst || canFireSecond)
                {
                    int stepIdx = firedCount + 1;
                    long downMs = Math.Max(sampleMs, NowMs());
                    if (stepIdx == 2 && !edges.IsDefaultOrEmpty && !TryApplyTwinLandedIfJumping(downMs, edges[0].To))
                        return Fail(expectedSteps, triggers, edges, "UnconfirmedLanding", $"step=1,target={edges[0].To}");

                    await _input.HoldAsync(KeyMask.Space, TimeSpan.FromMilliseconds(_options.SpaceHoldMs), ct).ConfigureAwait(false);
                    long upMs = Math.Max(downMs + (long)Math.Round(_options.SpaceHoldMs), NowMs());

                    double edgeLen = !edges.IsDefaultOrEmpty && firedCount < edges.Length
                        ? edges[firedCount].LengthM
                        : 1.5;
                    ApplyTwin(MotionEventKind.JumpSeen, KeyMask.Space, downMs, edgeLen);

                    if (stepIdx == 1) firstPressMs = downMs;
                    firedCount = stepIdx;
                    darkSinceLastPress = false;
                    triggers.Add(new StepJumpTriggerRecord(
                        stepIdx, score, downMs, upMs,
                        DisappearedConfirmed: false, DisappearedAtMs: null, RelitConfirmed: stepIdx == 2));
                }
                else if (firedCount == 1 && darkSinceLastPress && !edges.IsDefaultOrEmpty && edges.Length >= 1 &&
                         firstPressMs.HasValue && (sampleMs - firstPressMs.Value) / 1000.0 >= _options.JumpAnimationSeconds)
                {
                    if (!TryApplyTwinLandedIfJumping(sampleMs, edges[0].To))
                        return Fail(expectedSteps, triggers, edges, "UnconfirmedLanding", $"step=1,target={edges[0].To}");
                }

                if (firedCount == expectedSteps && darkSinceLastPress)
                {
                    double postHold = expectedSteps == 2 ? _options.PostSecondJumpHoldSeconds : _options.PostSingleJumpHoldSeconds;
                    if ((sampleMs - triggers[^1].DownMs) / 1000.0 >= postHold)
                        break;
                }

                if (firedCount == 0 && elapsedSec > _options.ApproachTimeoutSeconds)
                    return Fail(expectedSteps, triggers, edges, "PromptNotAppeared", $"elapsed={elapsedSec:F2}s,lastScore={score:F3}");

                if (firedCount > 0 && !darkSinceLastPress &&
                    (sampleMs - triggers[^1].DownMs) / 1000.0 > _options.DarkConfirmTimeoutSeconds)
                    return Fail(expectedSteps, triggers, edges, "PromptDidNotDisappear", $"step={firedCount},score={score:F3}");

                if (expectedSteps == 2 && firedCount == 1 && darkSinceLastPress && firstPressMs.HasValue &&
                    (sampleMs - firstPressMs.Value) / 1000.0 > _options.RelitTimeoutSeconds)
                    return Fail(expectedSteps, triggers, edges, "SecondPromptNotAppeared", $"sinceFirst={(sampleMs - firstPressMs.Value) / 1000.0:F2}s");

                if (elapsedSec > totalTimeoutSec)
                    return Fail(expectedSteps, triggers, edges, "StepTimeout", $"elapsed={elapsedSec:F2}s,fired={firedCount}");

                if (_options.PollInterval > TimeSpan.Zero)
                    await _delayAsync(_options.PollInterval, ct).ConfigureAwait(false);
            }
        }

        long releaseMs = NowMs();
        ApplyTwin(MotionEventKind.Up, dirOnly, releaseMs);

        if (triggers.Count > 0)
        {
            double sinceLastJump = (releaseMs - triggers[^1].DownMs) / 1000.0;
            double remainingAnim = Math.Max(0, _options.JumpAnimationSeconds - sinceLastJump);
            if (remainingAnim > 0)
                await _delayAsync(TimeSpan.FromSeconds(remainingAnim), ct).ConfigureAwait(false);

            if (!edges.IsDefaultOrEmpty && !TryApplyTwinLandedIfJumping(NowMs(), edges[^1].To))
            {
                if (_twin?.Current.Phase == MotionPhase.Jumping)
                    ApplyTwin(MotionEventKind.Contact, KeyMask.None, NowMs());
                return new StepSequenceResult(false, "UnconfirmedLanding", expectedSteps, firedCount,
                    triggers.ToImmutableArray(), MapOpens: 0, $"steps={firedCount}/{expectedSteps},unconfirmedLanding");
            }
        }

        return new StepSequenceResult(
            Succeeded: firedCount == expectedSteps && triggers.TrueForAll(t => t.DisappearedConfirmed),
            FailureCode: null,
            ExpectedSteps: expectedSteps,
            ExecutedSteps: firedCount,
            Triggers: triggers.ToImmutableArray(),
            MapOpens: 0,
            Evidence: $"steps={firedCount}/{expectedSteps},mapOpens=0");
    }

    private StepSequenceResult Fail(int expected, List<StepJumpTriggerRecord> triggers, ImmutableArray<NavEdge> edges, string code, string evidence)
    {
        if (triggers.Count > 0 && !edges.IsDefaultOrEmpty && _twin?.Current.Phase == MotionPhase.Jumping)
        {
            int idx = Math.Clamp(triggers.Count - 1, 0, edges.Length - 1);
            if (!TryApplyTwinLandedIfJumping(NowMs(), edges[idx].To))
                TryApplyTwinLandedIfJumping(NowMs(), edges[idx].From);
        }
        if (_twin?.Current.Phase == MotionPhase.Jumping)
        {
            var st = _twin.Current.State;
            TryApplyTwinLandedIfJumping(NowMs(), new CellId((int)Math.Round(st.Col), (int)Math.Round(st.Row), st.Layer));
        }
        ApplyTwin(MotionEventKind.Up, _twin?.Current.State.ActiveKeys & MotionModel.Directions ?? KeyMask.None, NowMs());
        if (_twin?.Current.Phase == MotionPhase.Jumping)
            ApplyTwin(MotionEventKind.Contact, KeyMask.None, NowMs());
        return new StepSequenceResult(false, code, expected, triggers.Count, triggers.ToImmutableArray(), MapOpens: 0, evidence);
    }

    private long NowMs() => _twin is not null ? Math.Max(_twin.Current.MonoMs, _clockMs()) : _clockMs();

    private void ApplyTwin(MotionEventKind kind, KeyMask keys, long monoMs, double forwardM = 0, CellId? landing = null)
    {
        if (_twin is null) return;
        var cur = _twin.Current;
        _twin.Apply(new MotionEvent(cur.Seq + 1, Math.Max(cur.MonoMs, monoMs), kind, keys, 0, forwardM, 0, InWorld: true)
        {
            Mode = InputMode.World,
            Landing = landing,
            WaitingForStepPrompt = kind == MotionEventKind.Down
        });
    }

    private bool TryApplyTwinLandedIfJumping(long monoMs, CellId landing)
    {
        if (_twin?.Current.Phase != MotionPhase.Jumping) return true;
        try
        {
            ApplyTwin(MotionEventKind.Landed, KeyMask.None, monoMs, landing: landing);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Trace.TraceWarning("StepSequenceLandingUnconfirmed Target={0} Error={1}", landing, ex.Message);
            return false;
        }
    }
}
