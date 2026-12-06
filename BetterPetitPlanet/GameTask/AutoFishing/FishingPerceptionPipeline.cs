using System;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Coordinated perception pipeline for rod detection, Tab tool wheel, dual-channel bite, and tension line tracking.
/// Zero disk IO during Analyze; disposes all temporary OpenCvSharp Mats deterministically.
/// </summary>
public sealed class FishingPerceptionPipeline : IDisposable
{
    public FishingTemplateBank Templates { get; }
    public CurrentToolDetector CurrentToolDetector { get; }
    public ToolWheelDetector ToolWheelDetector { get; }
    public HighlightPinDetector HighlightPinDetector { get; }
    public FishingBiteDetector BiteDetector { get; }
    public FishingTensionDetector TensionDetector { get; }
    public FishingShadowDetector ShadowDetector { get; }
    public RoundLineRegionTracker? LineRegionTracker { get; }

    private readonly bool _ownsTemplates;

    public FishingPerceptionPipeline(
        FishingTemplateBank? templates = null,
        bool enableLineRegionLock = true,
        bool preferGoldenShadow = true)
    {
        _ownsTemplates = templates is null;
        Templates = templates ?? FishingTemplateBank.LoadFromDirectory();
        CurrentToolDetector = new CurrentToolDetector(Templates);
        ToolWheelDetector = new ToolWheelDetector(Templates);
        HighlightPinDetector = new HighlightPinDetector(Templates);
        BiteDetector = new FishingBiteDetector(HighlightPinDetector);
        TensionDetector = new FishingTensionDetector();
        ShadowDetector = new FishingShadowDetector(preferGolden: preferGoldenShadow);
        LineRegionTracker = enableLineRegionLock ? new RoundLineRegionTracker() : null;
    }

    public void ResetRound() => LineRegionTracker?.Reset();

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
        var bite = BiteDetector.Detect(
            bgr,
            isWheelOpen: toolWheel.IsOpen,
            tabVisible: currentTool.TabVisible,
            sharedHsv: sharedHsv);
        var tension = TensionDetector.Detect(
            bgr,
            nowMs: nowMs,
            regionTracker: LineRegionTracker,
            sharedHsv: sharedHsv);
        bool isActivelyReeling = tension.IsReelIconPresent && !currentTool.TabVisible;
        var shadow = detectShadow && !toolWheel.IsOpen && !isActivelyReeling
            ? ShadowDetector.Detect(bgr)
            : new ShadowResult();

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

    public void Dispose()
    {
        ToolWheelDetector.Dispose();
        TensionDetector.Dispose();
        ShadowDetector.Dispose();
        if (_ownsTemplates)
            Templates.Dispose();
    }
}
