using System.Collections.Immutable;
using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.QuickCatch;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.App.Pages;

public enum BugAssistRunMode { AutoCatch, VisionOnly }

public abstract class QuickCatchAssistViewModel(
    UILocalization text,
    AppLifetime lifetime,
    ICaptureHub capture,
    IAutomationHost host,
    ShellAutomation automation,
    string primaryModuleId,
    string pinClassKey) : ModulePageViewModel(text, lifetime, capture, host, primaryModuleId)
{
    private QuickCatchTelemetry? _catchTelemetry;
    private BugDetectionTelemetry? _detectionTelemetry;

    public abstract string CardTitle { get; }
    public abstract string DescriptionText { get; }
    public abstract string BannerHint { get; }
    public abstract string PreviewPanelTitle { get; }
    public abstract string AutoSwitchLabel { get; }
    public abstract string AutoSwitchTooltip { get; }
    public virtual bool SupportsVisionOnlyMode => false;
    public virtual bool IsVisionOnly => false;
    public bool ShowAutoSwitchTool => !IsVisionOnly;
    public virtual IReadOnlyList<LocalizedChoice<BugAssistRunMode>> RunModes => [];
    public virtual BugAssistRunMode RunMode { get => BugAssistRunMode.AutoCatch; set { } }
    public abstract bool AutoSwitchTool { get; set; }

    public string StartButtonText => Text.Get(IsVisionOnly ? "UI.Detection.Start" : "UI.QuickCatch.Start");
    public string ModeBadgeText => Text.Get(IsVisionOnly ? "UI.Detection.VisionOnly" : "UI.QuickCatch.SemiAutoBadge");
    public string MetricLabel => Text.Get(IsVisionOnly ? "UI.Detection.Target" : "UI.QuickCatch.TriggerCount");
    public string StaminaText => IsVisionOnly ? Text.Get("UI.Detection.VisionOnly") : automation.DescribeStamina(Text);

    public string StatusDetailText => !string.IsNullOrWhiteSpace(StatusMessage)
        ? StatusMessage
        : _catchTelemetry is { LastGuardReason: GuardStopReason.ToolNotInWheel }
            ? Text.Get("UI.Guard.ToolNotInWheel")
            : ModuleReasonText;

    private int MatchCount => IsVisionOnly
        ? _detectionTelemetry?.Matches.Length ?? 0
        : _catchTelemetry?.Matches.IsDefaultOrEmpty == false ? _catchTelemetry.Matches.Length : 0;

    public string ActivityBadgeText => !IsRunning
        ? Text.Get("UI.Detection.Idle")
        : MatchCount > 0
            ? Text.Get("UI.Detection.Bugs.Found", ("count", MatchCount))
            : Text.Get("UI.Detection.Monitoring");

    public string MetricValueText => IsVisionOnly
        ? Text.Get("UI.Detection.Count", ("count", IsRunning ? MatchCount : 0))
        : Text.Get("UI.QuickCatch.Count", ("count", _catchTelemetry?.AcceptedCatches ?? 0));

    public string DetailText
    {
        get
        {
            if (!IsRunning)
                return Text.Get("UI.QuickCatch.DetailIdle");
            if (_catchTelemetry is { LastGuardReason: GuardStopReason.ToolNotInWheel })
                return Text.Get("UI.Guard.ToolNotInWheel");
            if (!IsVisionOnly && _catchTelemetry?.LatestCollectible is { } item && !string.IsNullOrWhiteSpace(item.Name))
                return Text.Get("UI.QuickCatch.LatestCollectible", ("name", item.Name));

            var matches = ActiveMatches();
            if (matches.IsDefaultOrEmpty)
                return Text.Get("UI.QuickCatch.Monitoring");
            return string.Join(" · ", matches.Select((match, index) =>
                Text.Get("UI.Detection.Bugs.Target", ("index", index + 1),
                    ("confidence", match.Confidence.ToString("P0", Text.Culture)),
                    ("width", match.ClientBounds.Width), ("height", match.ClientBounds.Height))));
        }
    }

    public string PreviewStatusText => IsRunning ? DetailText : CaptureStatusText;

    private ImmutableArray<HighlightPinMatch> ActiveMatches() =>
        IsVisionOnly
            ? _detectionTelemetry?.Matches ?? []
            : _catchTelemetry?.Matches ?? [];

    private CaptureFrameInfo ActiveFrameInfo() =>
        IsVisionOnly
            ? _detectionTelemetry?.Frame ?? default
            : _catchTelemetry?.Frame ?? default;

    protected void NotifyAssistChanged() =>
        OnPropertiesChanged(
            nameof(IsVisionOnly), nameof(ShowAutoSwitchTool), nameof(StartButtonText), nameof(ModeBadgeText),
            nameof(MetricLabel), nameof(StaminaText), nameof(StatusDetailText), nameof(ActivityBadgeText),
            nameof(MetricValueText), nameof(DetailText), nameof(PreviewStatusText));

    protected override void OnTelemetry(AutomationTelemetry? telemetry)
    {
        _catchTelemetry = IsRunning ? telemetry as QuickCatchTelemetry : null;
        _detectionTelemetry = IsRunning ? telemetry as BugDetectionTelemetry : null;
        NotifyAssistChanged();
    }

    protected override (long Seq, long Generation, PreviewFrame Frame)? ReadPreview(long after)
    {
        var frameInfo = ActiveFrameInfo();
        var matches = ActiveMatches();
        using var reference = Capture.TryAcquireLatestFrame(after);
        if (reference is null || Capture.CapturePreview(reference, PreviewWidth) is not { } frame)
            return null;

        IEnumerable<PreviewRectangle>? overlays = IsRunning &&
            frameInfo.Generation == frame.Generation &&
            Math.Abs(frameInfo.FrameSeq - frame.FrameSeq) <= 10 &&
            !matches.IsDefaultOrEmpty
            ? matches.Select(match =>
            {
                var (label, colorHex, isDashed) = VisionBoxStyles.DescribeClass(pinClassKey, Text, (float)match.Confidence);
                return new PreviewRectangle(match.ClientBounds, PreviewAccent.Primary, label, colorHex, isDashed);
            })
            : null;

        return (frame.FrameSeq, frame.Generation, PreviewFrame.FromCapture(frame, overlays));
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(CardTitle), nameof(DescriptionText), nameof(BannerHint),
            nameof(PreviewPanelTitle), nameof(AutoSwitchLabel), nameof(AutoSwitchTooltip));
        NotifyAssistChanged();
    }
}

public sealed class BugCatchingViewModel(
    UILocalization text,
    AppLifetime lifetime,
    ICaptureHub capture,
    IAutomationHost host,
    ShellAutomation automation,
    IConfigService config)
    : QuickCatchAssistViewModel(text, lifetime, capture, host, automation, "bug-catching", "bug_pin")
{
    private BugAssistRunMode _runMode = BugAssistRunMode.AutoCatch;

    protected override string ActiveModuleId =>
        _runMode == BugAssistRunMode.VisionOnly ? BugDetectionModule.Id : "bug-catching";

    public override bool SupportsVisionOnlyMode => true;
    public override bool IsVisionOnly => _runMode == BugAssistRunMode.VisionOnly;

    public override IReadOnlyList<LocalizedChoice<BugAssistRunMode>> RunModes { get; } =
        text.Choices(Enum.GetValues<BugAssistRunMode>(), "UI.BugCatching.Mode.");

    public override BugAssistRunMode RunMode
    {
        get => _runMode;
        set
        {
            if (value == _runMode || IsRunning) return;
            _runMode = value;
            OnPropertyChanged();
            OnPreviewTick();
            NotifyAssistChanged();
        }
    }

    public override bool AutoSwitchTool
    {
        get => config.Config.BugCatching.AutoSwitchTool;
        set
        {
            if (value == AutoSwitchTool) return;
            TryChange(() => config.Update(current => current with
            {
                BugCatching = current.BugCatching with { AutoSwitchTool = value }
            }));
            OnPropertyChanged();
        }
    }

    public override string CardTitle => Text.Get("UI.Page.BugCatching");
    public override string DescriptionText => Text.Get(IsVisionOnly ? "UI.Detection.Bugs.Description" : "UI.BugCatching.Description");
    public override string BannerHint => Text.Get(IsVisionOnly ? "UI.Detection.BannerHint" : "UI.BugCatching.BannerHint");
    public override string PreviewPanelTitle => Text.Get("UI.Detection.Bugs.Preview");
    public override string AutoSwitchLabel => Text.Get("UI.Trigger.BugTool");
    public override string AutoSwitchTooltip => Text.Get("UI.BugCatching.AutoSwitchTooltip");
}

public sealed class BeachcombingViewModel(
    UILocalization text,
    AppLifetime lifetime,
    ICaptureHub capture,
    IAutomationHost host,
    ShellAutomation automation,
    IConfigService config)
    : QuickCatchAssistViewModel(text, lifetime, capture, host, automation, "beachcombing", "beach_pin")
{
    public override bool AutoSwitchTool
    {
        get => config.Config.Beachcombing.AutoSwitchTool;
        set
        {
            if (value == AutoSwitchTool) return;
            TryChange(() => config.Update(current => current with
            {
                Beachcombing = current.Beachcombing with { AutoSwitchTool = value }
            }));
            OnPropertyChanged();
        }
    }

    public override string CardTitle => Text.Get("UI.Page.Beachcombing");
    public override string DescriptionText => Text.Get("UI.Beachcombing.Description");
    public override string BannerHint => Text.Get("UI.Beachcombing.BannerHint");
    public override string PreviewPanelTitle => Text.Get("UI.Beachcombing.Preview");
    public override string AutoSwitchLabel => Text.Get("UI.Trigger.BeachTool");
    public override string AutoSwitchTooltip => Text.Get("UI.Beachcombing.AutoSwitchTooltip");
}
