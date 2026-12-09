using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Coordinated perception pipeline for rod detection, Tab tool wheel, dual-channel bite, tension line tracking,
/// and YOLO11 fishing perception (fishing_v1.onnx: 6 classes) with OpenCV fallback.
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

    private readonly YoloModelManager? _yoloModels;
    private readonly bool _ownsTemplates;
    private long _lastYoloRunMs = long.MinValue;
    private ShadowResult _cachedYoloShadow = new();

    public bool PreferFiveSchool { get; set; }

    public FishingPerceptionPipeline(
        FishingTemplateBank? templates = null,
        bool enableLineRegionLock = true,
        bool preferGoldenShadow = true,
        YoloModelManager? yoloModels = null)
    {
        _ownsTemplates = templates is null;
        _yoloModels = yoloModels;
        Templates = templates ?? FishingTemplateBank.LoadFromDirectory();
        CurrentToolDetector = new CurrentToolDetector(Templates);
        ToolWheelDetector = new ToolWheelDetector(Templates);
        HighlightPinDetector = new HighlightPinDetector(Templates);
        BiteDetector = new FishingBiteDetector(HighlightPinDetector);
        TensionDetector = new FishingTensionDetector();
        FishMotionTracker = new FishingFishMotionTracker();
        ShadowDetector = new FishingShadowDetector(preferGolden: preferGoldenShadow);
        LineRegionTracker = enableLineRegionLock ? new RoundLineRegionTracker() : null;
    }

    public void ResetRound()
    {
        LineRegionTracker?.Reset();
        FishMotionTracker.Reset();
        _lastYoloRunMs = long.MinValue;
        _cachedYoloShadow = new ShadowResult();
    }

    public FishingFrameObservation Analyze(Mat bgr, long nowMs = 0, bool matchWheelSlots = true, bool detectShadow = false)
    {
        if (bgr is null || bgr.Empty())
        {
            return new FishingFrameObservation(
                nowMs, 0, 0,
                new CurrentToolResult(),
                new ToolWheelResult(),
                new BiteResult(),
                new TensionResult(),
                new ShadowResult());
        }

        using Mat sharedHsv = new();
        Cv2.CvtColor(bgr, sharedHsv, ColorConversionCodes.BGR2HSV);

        var currentTool = CurrentToolDetector.Detect(bgr);
        var toolWheel = ToolWheelDetector.Detect(bgr, matchSlots: matchWheelSlots);
        bool isNonFishingTool = CurrentToolDetector.IsNonFishingTool(currentTool.Tool);

        var bite = isNonFishingTool
            ? new BiteResult()
            : BiteDetector.Detect(
                bgr,
                isWheelOpen: toolWheel.IsOpen,
                tabVisible: currentTool.TabVisible,
                sharedHsv: sharedHsv);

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
            bool hasLine = tension.PrimaryLine is not null && tension.Level != TensionLevel.None;
            isActivelyReeling = tension.IsReelIconPresent;
            if (isActivelyReeling)
            {
                var motion = FishMotionTracker.Update(bgr, nowMs, tension.Level, tension.PrimaryLine);
                tension = tension with
                {
                    FishVel1080PerSec = motion.Vel1080PerSec,
                    IsFishStalled = motion.IsStalled,
                    HasLineEvidence = hasLine
                };
            }
            else
            {
                FishMotionTracker.Reset();
                tension = tension with { HasLineEvidence = hasLine };
            }
        }
        else
        {
            FishMotionTracker.Reset();
            LineRegionTracker?.Reset();
            tension = new TensionResult();
        }

        ShadowResult shadow;
        if (!detectShadow || toolWheel.IsOpen || isActivelyReeling)
        {
            shadow = new ShadowResult();
        }
        else
        {
            shadow = DetectShadowWithYoloOrFallback(bgr, nowMs);
        }

        return new FishingFrameObservation(
            nowMs,
            bgr.Width,
            bgr.Height,
            currentTool,
            toolWheel,
            bite,
            tension,
            shadow);
    }

    private ShadowResult DetectShadowWithYoloOrFallback(Mat bgr, long nowMs)
    {
        if (_yoloModels is not null)
        {
            var yolo = _yoloModels.GetOrLoad(YoloModelKind.Fishing);
            if (yolo.IsAvailable)
            {
                // Throttle 960px YOLO to ~10 FPS during 8ms high-frequency bite polling
                if (nowMs > 0 && _lastYoloRunMs != long.MinValue && (nowMs - _lastYoloRunMs) < YoloMinIntervalMs)
                    return _cachedYoloShadow;

                var detections = yolo.Detect(bgr);
                var result = BuildYoloShadowResult(detections, yolo.ExecutionProviderName, bgr.Width, bgr.Height);
                _lastYoloRunMs = nowMs;
                _cachedYoloShadow = result;
                return result;
            }
        }

        return ShadowDetector.Detect(bgr);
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
        TensionDetector.Dispose();
        FishMotionTracker.Dispose();
        ShadowDetector.Dispose();
        if (_ownsTemplates)
            Templates.Dispose();
    }
}
