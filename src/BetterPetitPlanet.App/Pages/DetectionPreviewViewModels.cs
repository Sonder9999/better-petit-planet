using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.QuickCatch;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.App.Pages;

public abstract class DetectionPreviewViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, string moduleId) : ModulePageViewModel(text, lifetime, capture, host, moduleId)
{
    public abstract string CardTitle { get; }
    public abstract string DescriptionText { get; }
    public abstract string EngineBadgeText { get; }
    public abstract string PreviewPanelTitle { get; }
    public virtual string BannerHint => Text.Get("UI.Detection.BannerHint");
    public abstract string DetectionBadgeText { get; }
    public abstract string EngineStatusText { get; }
    public abstract string DetectedCountText { get; }
    public abstract string DetectionDetailText { get; }
    public virtual string PreviewStatusText => IsRunning ? DetectionDetailText : CaptureStatusText;

    protected void NotifyDetection() =>
        OnPropertiesChanged(nameof(DetectionBadgeText), nameof(EngineStatusText), nameof(DetectedCountText),
            nameof(DetectionDetailText), nameof(PreviewStatusText));

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(CardTitle), nameof(DescriptionText), nameof(EngineBadgeText),
            nameof(PreviewPanelTitle), nameof(BannerHint));
        NotifyDetection();
    }
}

public sealed class BugDetectionViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture, IAutomationHost host)
    : DetectionPreviewViewModel(text, lifetime, capture, host, BugDetectionModule.Id)
{
    private BugDetectionTelemetry? _telemetry;

    public override string CardTitle => Text.Get("UI.Page.BugDetection");
    public override string DescriptionText => Text.Get("UI.Detection.Bugs.Description");
    public override string EngineBadgeText => Text.Get("UI.Detection.Bugs.Engine");
    public override string PreviewPanelTitle => Text.Get("UI.Detection.Bugs.Preview");

    private int MatchCount => _telemetry?.Matches.Length ?? 0;

    public override string DetectionBadgeText => !IsRunning
        ? Text.Get("UI.Detection.Idle")
        : MatchCount > 0 ? Text.Get("UI.Detection.Bugs.Found", ("count", MatchCount)) : Text.Get("UI.Detection.Monitoring");

    public override string EngineStatusText => !IsRunning
        ? Text.Get("UI.Detection.Bugs.StartHint")
        : MatchCount > 0
            ? Text.Get("UI.Detection.Bugs.Confidence", ("count", MatchCount),
                ("confidence", _telemetry!.Matches.Max(m => m.Confidence).ToString("P0", Text.Culture)))
            : Text.Get("UI.Detection.Bugs.Wait");

    public override string DetectedCountText => Text.Get("UI.Detection.Count", ("count", IsRunning ? MatchCount : 0));

    public override string DetectionDetailText
    {
        get
        {
            if (!IsRunning)
                return Text.Get("UI.Detection.Bugs.DetailStart");
            if (_telemetry is null || _telemetry.Matches.IsDefaultOrEmpty)
                return Text.Get("UI.Detection.Bugs.NoTargets");
            return string.Join(" · ", _telemetry.Matches.Select((match, index) =>
                Text.Get("UI.Detection.Bugs.Target", ("index", index + 1),
                    ("confidence", match.Confidence.ToString("P0", Text.Culture)),
                    ("width", match.ClientBounds.Width), ("height", match.ClientBounds.Height))));
        }
    }

    protected override void OnTelemetry(AutomationTelemetry? telemetry)
    {
        _telemetry = IsRunning ? telemetry as BugDetectionTelemetry : null;
        NotifyDetection();
    }

    protected override (long Seq, long Generation, PreviewFrame Frame)? ReadPreview(long after)
    {
        var bugTelemetry = _telemetry;
        using var reference = Capture.TryAcquireLatestFrame(after);
        if (reference is null || Capture.CapturePreview(reference, PreviewWidth) is not { } frame)
            return null;

        IEnumerable<PreviewRectangle>? overlays = bugTelemetry is not null &&
            bugTelemetry.Frame.Generation == frame.Generation &&
            Math.Abs(bugTelemetry.Frame.FrameSeq - frame.FrameSeq) <= 10 &&
            !bugTelemetry.Matches.IsDefaultOrEmpty
            ? bugTelemetry.Matches.Select(match =>
            {
                var (label, colorHex, isDashed) = VisionBoxStyles.DescribeClass("bug_pin", Text, (float)match.Confidence);
                return new PreviewRectangle(match.ClientBounds, PreviewAccent.Primary, label, colorHex, isDashed);
            })
            : null;

        return (frame.FrameSeq, frame.Generation, PreviewFrame.FromCapture(frame, overlays));
    }
}
