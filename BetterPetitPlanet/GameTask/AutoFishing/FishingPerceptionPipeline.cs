using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Coordinated perception pipeline for rod detection, Tab tool wheel, dual-channel bite, tension line tracking,
/// and YOLO11 fishing perception (fishing_v4.onnx: 6 classes) with OpenCV fallback.
/// Zero disk IO during Analyze; disposes all temporary OpenCvSharp Mats deterministically.
/// </summary>
public sealed class FishingPerceptionPipeline : IDisposable
{
    private const long YoloMinIntervalMs = 100;

    public FishingTemplateBank Templates { get; }
    public CurrentToolDetector CurrentToolDetector { get; }
    public ToolWheelDetector ToolWheelDetector { get; }
    public HighlightPinDetector HighlightPinDetector { get; }
    public FishingBiteDetector BiteDetector { get; }
    public FishingTensionDetector TensionDetector { get; }
    public FishingFishMotionTracker FishMotionTracker { get; }
    public FishingShadowDetector ShadowDetector { get; }
    public RoundLineRegionTracker? LineRegionTracker { get; }

    private readonly Mat _sharedHsv = new();
    private readonly YoloModelManager? _yoloModels;
    private readonly bool _ownsTemplates;
    private long _lastYoloRunMs = long.MinValue;
    private ShadowResult _cachedYoloShadow = new();
    private IReadOnlyList<YoloDetection> _lastRawYoloDetections = Array.Empty<YoloDetection>();
    private bool _yoloConfirmedValid;

    public bool PreferFiveSchool { get; set; }
    public bool HasFishingYolo => _yoloModels?.GetOrLoad(YoloModelKind.Fishing).IsAvailable == true;
    public IReadOnlyList<YoloDetection> LastRawYoloDetections => _lastRawYoloDetections;

    public FishingPerceptionPipeline(
        FishingTemplateBank? templates = null,
        bool enableLineRegionLock = true,
        bool preferGoldenShadow = true,
        YoloModelManager? yoloModels = null, Core.Config.FishingReelConfig? reel = null)
    {
        _ownsTemplates = templates is null;
        _yoloModels = yoloModels;
        Templates = templates ?? FishingTemplateBank.LoadFromDirectory();
        CurrentToolDetector = new CurrentToolDetector(Templates);
        ToolWheelDetector = new ToolWheelDetector(Templates);
        HighlightPinDetector = new HighlightPinDetector(Templates);
        BiteDetector = new FishingBiteDetector(HighlightPinDetector);
        TensionDetector = new FishingTensionDetector(reel);
        FishMotionTracker = new FishingFishMotionTracker();
        ShadowDetector = new FishingShadowDetector(preferGolden: preferGoldenShadow);
        LineRegionTracker = enableLineRegionLock ? new RoundLineRegionTracker() : null;
    }

    public void ResetRound()
    {
        LineRegionTracker?.Reset();
        TensionDetector.Reset();
        FishMotionTracker.Reset();
        _lastYoloRunMs = long.MinValue;
        _cachedYoloShadow = new ShadowResult();
        _lastRawYoloDetections = Array.Empty<YoloDetection>();
    }

    public FishingFrameObservation Analyze(
        Mat bgr,
        long nowMs = 0,
        bool matchWheelSlots = true,
        bool detectShadow = false,
        bool detectAimRing = false,
        bool skipAimWhileTabVisible = false)
    {
        if (bgr is null || bgr.Empty())
        {
            ResetRound();
            return new FishingFrameObservation(
                nowMs, 0, 0,
                new CurrentToolResult(),
                new ToolWheelResult(),
                new BiteResult(),
                new TensionResult(),
                new ShadowResult(),
                default);
        }

        Mat sharedHsv = _sharedHsv;
        Cv2.CvtColor(bgr, sharedHsv, ColorConversionCodes.BGR2HSV);

        var currentTool = CurrentToolDetector.Detect(bgr);
        if (skipAimWhileTabVisible && currentTool.TabVisible)
            detectShadow = detectAimRing = false;
        var toolWheel = ToolWheelDetector.Detect(bgr, matchSlots: matchWheelSlots);
        bool isNonFishingTool = CurrentToolDetector.IsNonFishingTool(currentTool.Tool);

        // Only detect fishing line & reel icon when NOT holding a non-fishing tool,
        // NOT standing with Tab badge visible, and NOT inside the tool wheel.
        bool canDetectTension = !toolWheel.IsOpen && !currentTool.TabVisible && !isNonFishingTool;
        TensionResult tension;
        bool isActivelyReeling = false;
        if (canDetectTension)
        {
            tension = TensionDetector.Detect(
                bgr,
                nowMs: nowMs,
                regionTracker: LineRegionTracker,
                sharedHsv: sharedHsv);
            isActivelyReeling = tension.IsReelIconPresent;
            if (isActivelyReeling && tension.HasLineEvidence && tension.HasReliableEndpoints)
            {
                var motion = FishMotionTracker.Update(bgr, nowMs, tension.Level, tension.MotionLine);
                tension = tension with
                {
                    FishVel1080PerSec = motion.Vel1080PerSec,
                    HasMotionEvidence = FishMotionTracker.HasMotionEvidence,
                    IsFishStalled = motion.IsStalled
                };
            }
            else
            {
                FishMotionTracker.Reset();
            }
        }
        else
        {
            FishMotionTracker.Reset();
            LineRegionTracker?.Reset();
            TensionDetector.Reset();
            tension = new TensionResult(Failure: LineDetectionFailure.ToolBlocked);
        }

        var bite = isNonFishingTool
            ? new BiteResult()
            : BiteDetector.Detect(
                bgr,
                isWheelOpen: toolWheel.IsOpen,
                tabVisible: currentTool.TabVisible,
                sharedHsv: sharedHsv);

        ShadowResult shadow;
        if ((!detectShadow && !detectAimRing) || toolWheel.IsOpen || isActivelyReeling)
        {
            shadow = new ShadowResult();
        }
        else
        {
            shadow = DetectShadowWithYoloOrFallback(
                bgr,
                nowMs,
                allowCvShadowFallback: detectShadow,
                fastYoloCadence: detectAimRing);
        }

        AimRingResult aimRing = default;
        if (detectAimRing && !toolWheel.IsOpen && !isNonFishingTool && !isActivelyReeling)
        {
            aimRing = DetectAimRingFromYoloOrOpenCv(bgr, shadow);
        }

        return new FishingFrameObservation(
            nowMs,
            bgr.Width,
            bgr.Height,
            currentTool,
            toolWheel,
            bite,
            tension,
            shadow,
            aimRing);
    }

    private ShadowResult DetectShadowWithYoloOrFallback(
        Mat bgr,
        long nowMs,
        bool allowCvShadowFallback = true,
        bool fastYoloCadence = false)
    {
        if (_yoloModels is not null)
        {
            var yolo = _yoloModels.GetOrLoad(YoloModelKind.Fishing);
            if (yolo.IsAvailable)
            {
                // Throttle 960px YOLO to ~10 FPS during 8ms high-frequency bite polling,
                // or ~30 FPS while actively aiming for fast SolidLocked ring confirmation.
                long minInterval = fastYoloCadence ? 30 : YoloMinIntervalMs;
                if (nowMs > 0 && _lastYoloRunMs != long.MinValue && (nowMs - _lastYoloRunMs) < minInterval)
                    return _cachedYoloShadow;

                // Query YOLO at 0.15 so hard low-confidence samples (0.15..0.35) can be mined without extra inference,
                // while keeping runtime fishing predictions strictly >= 0.25 (and aim rings >= 0.40).
                var rawDetections = yolo.Detect(bgr, confThreshold: FishingSampleCollector.HardLowConfMin);
                _lastRawYoloDetections = rawDetections;
                var runtimeDetections = new List<YoloDetection>(rawDetections.Count);
                for (int i = 0; i < rawDetections.Count; i++)
                {
                    if (rawDetections[i].Confidence >= 0.25f)
                        runtimeDetections.Add(rawDetections[i]);
                }
                var result = BuildYoloShadowResult(runtimeDetections, yolo.ExecutionProviderName, bgr.Width, bgr.Height)
                    with { SampledAtMs = nowMs };
                _lastYoloRunMs = nowMs;
                _cachedYoloShadow = result;
                _yoloConfirmedValid = true;
                return result;
            }
        }

        // Once YOLO has successfully produced predictions in this session, never fall back to OpenCV
        // dark-blob detection on grassland/land frames.
        if (_yoloConfirmedValid || !allowCvShadowFallback)
            return new ShadowResult();

        return ShadowDetector.Detect(bgr) with { SampledAtMs = nowMs };
    }

    private static AimRingResult DetectAimRingFromYoloOrOpenCv(Mat bgr, ShadowResult shadow)
    {
        YoloDetection? bestSolid = null;
        YoloDetection? bestDashed = null;

        foreach (var d in shadow.SafeYoloDetections)
        {
            if (d.Confidence < 0.40f)
                continue;
            if (d.ClassId == 4 && (bestSolid is null || d.Confidence > bestSolid.Confidence))
                bestSolid = d;
            else if (d.ClassId == 5 && (bestDashed is null || d.Confidence > bestDashed.Confidence))
                bestDashed = d;
        }

        if (bestSolid is not null && (bestDashed is null || bestSolid.Confidence >= bestDashed.Confidence - 0.05f))
        {
            return BuildAimRingFromYolo(bestSolid, AimRingState.SolidLocked, bgr.Width, bgr.Height);
        }

        if (bestDashed is not null)
        {
            return BuildAimRingFromYolo(bestDashed, AimRingState.DashedNotLocked, bgr.Width, bgr.Height);
        }

        return FishingAimRingDetector.Detect(bgr);
    }

    private static AimRingResult BuildAimRingFromYolo(YoloDetection d, AimRingState state, int frameW, int frameH)
    {
        int x = Math.Clamp((int)Math.Round(d.X1), 0, Math.Max(0, frameW - 1));
        int y = Math.Clamp((int)Math.Round(d.Y1), 0, Math.Max(0, frameH - 1));
        int w = Math.Max(1, Math.Min(frameW - x, (int)Math.Round(d.X2 - d.X1)));
        int h = Math.Max(1, Math.Min(frameH - y, (int)Math.Round(d.Y2 - d.Y1)));
        var center = new FishingPoint2f(
            (float)Math.Clamp(d.NormX + d.NormW * 0.5, 0.0, 1.0),
            (float)Math.Clamp(d.NormY + d.NormH * 0.5, 0.0, 1.0));
        return new AimRingResult(
            state,
            SolidArcArea1080p: state == AimRingState.SolidLocked ? 400 : 0,
            DashedSegmentCount: state == AimRingState.DashedNotLocked ? 16 : 0,
            RingBox: new Rect(x, y, w, h),
            NormalizedCenter: center);
    }

    private ShadowResult BuildYoloShadowResult(
        IReadOnlyList<YoloDetection> detections,
        string providerName,
        int frameW,
        int frameH)
    {
        string backend = $"YOLO({providerName})";
        if (detections.Count == 0)
            return new ShadowResult(ShadowType.None, null, 0, Array.Empty<ShadowCandidate>(), detections, backend);

        double scaleTo540 = (960.0 * 540.0) / Math.Max(1.0, (double)frameW * frameH);
        var candidates = new List<ShadowCandidate>();

        foreach (var d in detections)
        {
            ShadowType? st = d.ClassId switch
            {
                0 => ShadowType.SingleShadow,
                1 => ShadowType.FiveFishSchool,
                2 => ShadowType.GoldenShadow,
                _ => null
            };
            if (st is null)
                continue;

            float cx = (d.X1 + d.X2) * 0.5f;
            float cy = (d.Y1 + d.Y2) * 0.5f;
            int bx = (int)Math.Round(d.X1);
            int by = (int)Math.Round(d.Y1);
            int bw = Math.Max(1, (int)Math.Round(d.X2 - d.X1));
            int bh = Math.Max(1, (int)Math.Round(d.Y2 - d.Y1));
            int area540 = Math.Max(1, (int)Math.Round(bw * bh * scaleTo540));

            double priorityBase = st.Value switch
            {
                ShadowType.GoldenShadow => ShadowDetector.PreferGolden ? 100_000.0 : 50_000.0,
                ShadowType.FiveFishSchool => PreferFiveSchool ? 110_000.0 : 60_000.0,
                _ => 20_000.0
            };

            candidates.Add(new ShadowCandidate(
                st.Value,
                new FishingPoint2f(cx, cy),
                priorityBase + d.Confidence * 1000.0,
                area540,
                new FishingPixelRect(bx, by, bw, bh),
                d.Confidence));
        }

        if (candidates.Count == 0)
            return new ShadowResult(ShadowType.None, null, 0, Array.Empty<ShadowCandidate>(), detections, backend);

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var best = candidates[0];
        return new ShadowResult(best.ShadowType, best.Center, 0, candidates, detections, backend);
    }

    public void Dispose()
    {
        ToolWheelDetector.Dispose();
        _sharedHsv.Dispose();
        TensionDetector.Dispose();
        FishMotionTracker.Dispose();
        ShadowDetector.Dispose();
        if (_ownsTemplates)
            Templates.Dispose();
    }
}
