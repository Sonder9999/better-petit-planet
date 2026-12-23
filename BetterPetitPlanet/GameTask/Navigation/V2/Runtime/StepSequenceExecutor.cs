using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

/// <summary>
/// Optional passive jump audio diagnostic hook (disabled by default per Phase 0.3).
/// Never triggers Space, never confirms tier landing, and never overrides vision.
/// </summary>
public interface IStepAudioDiagnostic
{
    bool Enabled { get; }
    void RecordJumpTrigger(int stepIndex, long monoMs);
}

public sealed record StepSequenceOptions
{
    // Phase 0.3 measured thresholds and timing bounds.
    public static readonly UvRect DefaultPromptSearchRoi = new(0.89844, 0.54167, 1.0, 0.73611);
    public static readonly UvRect DefaultPromptTemplateRoi = new(0.93594, 0.61111, 0.97344, 0.70694);

    public UvRect PromptSearchRoi { get; init; } = DefaultPromptSearchRoi;
    public UvRect PromptTemplateRoi { get; init; } = DefaultPromptTemplateRoi;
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
/// Phase 0.3 Space jump prompt detector using gold-ring/keycap color pre-screen
/// plus color TM_CCOEFF_NORMED matching inside normalized ROI (0.89844,0.54167,1.0,0.73611).
/// </summary>
public sealed class SpacePromptDetector : IDisposable
{
    private readonly StepSequenceOptions _options;
    private readonly Mat? _templateBgr;
    private readonly bool _ownsTemplate;

    public SpacePromptDetector(Mat? templateBgr = null, StepSequenceOptions? options = null, bool ownsTemplate = false)
    {
        _options = options ?? new StepSequenceOptions();
        _templateBgr = templateBgr;
        _ownsTemplate = ownsTemplate;
    }

    public static SpacePromptDetector FromReferenceFrame(Mat referenceFrameBgr, StepSequenceOptions? options = null)
    {
        var opts = options ?? new StepSequenceOptions();
        if (!FrameRoiMath.TryPixelRect(referenceFrameBgr.Width, referenceFrameBgr.Height, opts.PromptTemplateRoi, out var rect))
            throw new ArgumentOutOfRangeException(nameof(referenceFrameBgr));
        using var crop = new Mat(referenceFrameBgr, rect);
        return new SpacePromptDetector(crop.Clone(), opts, ownsTemplate: true);
    }

    public static SpacePromptDetector FromAssetFile(string filePath, StepSequenceOptions? options = null)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Space prompt template asset not found.", filePath);
        using var img = Cv2.ImRead(filePath, ImreadModes.Color);
        if (img.Empty())
            throw new InvalidDataException($"Failed to decode template image: {filePath}");

        var opts = options ?? new StepSequenceOptions();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (options is null && !string.IsNullOrEmpty(dir))
        {
            string manifestPath = Path.Combine(dir, "templates_manifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
                    int rw = doc.RootElement.TryGetProperty("referenceWidth", out var wEl) ? wEl.GetInt32() : opts.ReferenceWidth;
                    int rh = doc.RootElement.TryGetProperty("referenceHeight", out var hEl) ? hEl.GetInt32() : opts.ReferenceHeight;
                    if (rw > 0 && rh > 0)
                        opts = opts with { ReferenceWidth = rw, ReferenceHeight = rh };
                }
                catch { }
            }
        }
        // If a full-frame reference (like east.png) is supplied, crop the normalized template ROI.
        if (img.Width >= 800 && img.Height >= 450)
            return FromReferenceFrame(img, opts);

        return new SpacePromptDetector(img.Clone(), opts, ownsTemplate: true);
    }

    public double MatchScore(Mat frameBgr, out Uv matchedCenter)
    {
        matchedCenter = default;
        if (frameBgr is null || frameBgr.Empty()) return -1;
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, _options.PromptSearchRoi, out var searchRect))
            return -1;

        using var roi = new Mat(frameBgr, searchRect);
        if (_options.RequireColorPreScreen && !PassesGoldRingColorPreScreen(roi))
            return 0.0;

        if (_templateBgr is null || _templateBgr.Empty())
            return ComputeHeuristicGoldPromptScore(roi);

        double scaleX = frameBgr.Width / (double)_options.ReferenceWidth;
        double scaleY = frameBgr.Height / (double)_options.ReferenceHeight;
        int targetW = Math.Max(8, (int)Math.Round(_templateBgr.Width * scaleX));
        int targetH = Math.Max(8, (int)Math.Round(_templateBgr.Height * scaleY));

        Mat tpl = _templateBgr;
        bool disposeTpl = false;
        if (targetW != _templateBgr.Width || targetH != _templateBgr.Height)
        {
            tpl = new Mat();
            Cv2.Resize(_templateBgr, tpl, new Size(targetW, targetH), 0, 0, InterpolationFlags.Area);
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
                (searchRect.X + loc.X + tpl.Width * 0.5) / frameBgr.Width,
                (searchRect.Y + loc.Y + tpl.Height * 0.5) / frameBgr.Height);
            return maxVal;
        }
        finally
        {
            if (disposeTpl) tpl.Dispose();
        }
    }

    // Phase 0.3 edge.png reference RGB: gold ring (214,190,37), inner gold (176,135,24), white keycap/figure (233,231,214).
    private static bool PassesGoldRingColorPreScreen(Mat roiBgr)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(roiBgr, hsv, ColorConversionCodes.BGR2HSV);
        using var goldMask = new Mat();
        Cv2.InRange(hsv, new Scalar(15, 95, 110), new Scalar(36, 255, 255), goldMask);
        double goldRatio = Cv2.CountNonZero(goldMask) / (double)Math.Max(1, roiBgr.Width * roiBgr.Height);
        return goldRatio >= 0.008;
    }

    private static double ComputeHeuristicGoldPromptScore(Mat roiBgr)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(roiBgr, hsv, ColorConversionCodes.BGR2HSV);
        using var goldMask = new Mat();
        Cv2.InRange(hsv, new Scalar(16, 115, 130), new Scalar(34, 255, 255), goldMask);
        using var brightMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 195), new Scalar(180, 55, 255), brightMask);

        double area = Math.Max(1, roiBgr.Width * roiBgr.Height);
        double gold = Cv2.CountNonZero(goldMask) / area;
        double bright = Cv2.CountNonZero(brightMask) / area;
        if (gold < 0.015 || bright < 0.005) return 0.1;
        return Math.Clamp(0.55 + Math.Min(0.40, gold * 4.0), 0, 0.95);
    }

    public void Dispose()
    {
        if (_ownsTemplate) _templateBgr?.Dispose();
    }
}

/// <summary>
/// Executes SingleStep and continuous DoubleStep sequences strictly following Phase 0.3 measurements:
/// - Direction key remains continuously held across both tiers (never releases, never opens M map).
/// - Space fires (~65 ms) only when prompt score > 0.79 (and elapsed >= 0.68 s for jump 1).
/// - Unlocks next jump only after confirming disappearance (< 0.45).
/// - DoubleStep waits >= 0.95 s from jump 1 press AND prompt relit (> 0.79) before firing jump 2.
/// - Holds direction ~0.45 s after final jump, releases cleanly, and commits landing to Twin.
/// </summary>
public sealed class StepSequenceExecutor
{
    private readonly INavInput _input;
    private readonly ICaptureFrameSource _frames;
    private readonly SpacePromptDetector _detector;
    private readonly INavigationDigitalTwin? _twin;
    private readonly IStepAudioDiagnostic? _audioDiag;
    private readonly StepSequenceOptions _options;
    private readonly Func<long> _clockMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public StepSequenceExecutor(
        INavInput input,
        ICaptureFrameSource frames,
        SpacePromptDetector detector,
        INavigationDigitalTwin? twin = null,
        IStepAudioDiagnostic? audioDiag = null,
        StepSequenceOptions? options = null,
        Func<long>? clockMs = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _twin = twin;
        _audioDiag = audioDiag;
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
            // The direction lease has unwound. Leave an uncertain landing stopped for the next map fix.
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
            throw new ArgumentOutOfRangeException(nameof(expectedSteps), "Only 1 (SingleStep) or 2 (DoubleStep) steps are supported.");
        KeyMask dirOnly = moveDirection & MotionModel.Directions;
        // Validate even in standalone replay, before acquiring the direction lease.
        _ = MotionModel.Heading(dirOnly, _twin?.Current.State.CameraYawDeg ?? 0);

        _input.Mode = InputMode.World;
        var triggers = new List<StepJumpTriggerRecord>(expectedSteps);
        long startMs = NowMs();

        long? firstPressMs = null;
        bool darkSinceLastPress = false;
        long? lastDarkAtMs = null;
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
                    lastDarkAtMs = sampleMs;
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

                    if (_audioDiag is { Enabled: true })
                        _audioDiag.RecordJumpTrigger(stepIdx, downMs);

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

                // Exit condition after final step: dark confirmed AND post-jump directional hold satisfied.
                if (firedCount == expectedSteps && darkSinceLastPress)
                {
                    double postHold = expectedSteps == 2 ? _options.PostSecondJumpHoldSeconds : _options.PostSingleJumpHoldSeconds;
                    if ((sampleMs - triggers[^1].DownMs) / 1000.0 >= postHold)
                        break;
                }

                // Failure timeout checks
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

        // Direction key has now been released. Wait for remaining jump animation and commit final landing.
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
                return new StepSequenceResult(
                    Succeeded: false,
                    FailureCode: "UnconfirmedLanding",
                    ExpectedSteps: expectedSteps,
                    ExecutedSteps: firedCount,
                    Triggers: triggers.ToImmutableArray(),
                    MapOpens: 0,
                    Evidence: $"steps={firedCount}/{expectedSteps},target={edges[^1].To},unconfirmedLanding");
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
            Mode = InputMode.World, Landing = landing, WaitingForStepPrompt = kind == MotionEventKind.Down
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
            Serilog.Log.Warning("StepSequenceExecutor landing unconfirmed at {Landing}: {Message}", landing, ex.Message);
            return false;
        }
    }
}
