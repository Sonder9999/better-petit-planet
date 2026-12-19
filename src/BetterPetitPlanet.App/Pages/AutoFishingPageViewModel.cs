using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.AutoFishing;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class AutoFishingPageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, ShellAutomation automation, IConfigService config)
    : ModulePageViewModel(text, lifetime, capture, host, AutoFishingModule.Id)
{
    private FishingTelemetry? _fishing;
    public IReadOnlyList<LocalizedChoice<FishingReelAlgorithmDescriptor>> Algorithms { get; } =
        FishingReelAlgorithmRegistry.All.Select(algorithm => text.Choice(algorithm, algorithm.LocalizationKey)).ToArray();

    public LocalizedChoice<FishingReelAlgorithmDescriptor> SelectedAlgorithm
    {
        get => Algorithms.First(item => item.Value.Id == FishingReelAlgorithmRegistry.ParseConfigKey(config.Config.AutoFishing.ReelMode));
        set
        {
            if (value is null || value == SelectedAlgorithm)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { ReelMode = value.Value.ConfigKey }
            }));
            OnPropertyChanged();
        }
    }

    public bool AutoCast
    {
        get => config.Config.AutoFishing.AutoCastEnabled;
        set
        {
            if (value == AutoCast)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { AutoCastEnabled = value }
            }));
            OnPropertyChanged();
        }
    }

    public bool AutoHook
    {
        get => config.Config.AutoFishing.AutoHookOnBiteEnabled;
        set
        {
            if (value == AutoHook)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { AutoHookOnBiteEnabled = value }
            }));
            OnPropertyChanged();
        }
    }

    public bool EnableLineRegionLock
    {
        get => config.Config.AutoFishing.EnableLineRegionLock;
        set
        {
            if (value == EnableLineRegionLock)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { EnableLineRegionLock = value }
            }));
            OnPropertyChanged(nameof(EnableLineRegionLock));
        }
    }

    public bool EnableShadowDetection
    {
        get => config.Config.AutoFishing.EnableShadowDetection;
        set
        {
            if (value == EnableShadowDetection)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { EnableShadowDetection = value }
            }));
            OnPropertyChanged(nameof(EnableShadowDetection));
        }
    }

    public string TensionStatusText => Text.Get(_fishing?.Tension switch
    {
        TensionLevel.RedDanger => "UI.Fishing.Tension.RedDanger",
        TensionLevel.YellowCaution => "UI.Fishing.Tension.YellowCaution",
        TensionLevel.WhiteSafe => "UI.Fishing.Tension.WhiteSafe",
        _ => "UI.Fishing.Tension.Waiting"
    });

    public string ShadowStatusText => Text.Get(_fishing?.Shadow switch
    {
        ShadowType.GoldenShadow => "UI.Fishing.Shadow.GoldenShadow",
        ShadowType.FiveFishSchool => "UI.Fishing.Shadow.FiveFishSchool",
        ShadowType.SingleShadow => "UI.Fishing.Shadow.SingleShadow",
        _ => "UI.Fishing.Shadow.Waiting"
    });

    public string StageText => Text.Get($"UI.Fishing.Stage.{_fishing?.Stage ?? FishingStage.Idle}");
    public string StaminaText => automation.DescribeStamina(Text);

    protected override Task OnVisitAsync(CancellationToken token)
    {
        OnPropertyChanged(nameof(StaminaText));
        return base.OnVisitAsync(token);
    }

    protected override void OnTelemetry(AutomationTelemetry? telemetry)
    {
        _fishing = IsRunning ? telemetry as FishingTelemetry : null;
        OnPropertiesChanged(nameof(StageText), nameof(StaminaText), nameof(TensionStatusText), nameof(ShadowStatusText));
    }

    protected override (long Seq, long Generation, PreviewFrame Frame)? ReadPreview(long after)
    {
        var fishing = _fishing;
        using var reference = Capture.TryAcquireLatestFrame(after);
        if (reference is null || Capture.CapturePreview(reference, PreviewWidth) is not { } frame)
            return null;
        bool hasFreshBoxes = fishing is not null && fishing.CaptureGeneration == frame.Generation &&
            fishing.FrameSeq is { } seq && Math.Abs(seq - frame.FrameSeq) <= 15 && !fishing.Boxes.IsEmpty;
        var overlays = hasFreshBoxes
            ? fishing!.Boxes.Select(MapFishingBox)
            : [MapRoiBox(frame.ClientScreenRect.Size)];
        return (frame.FrameSeq, frame.Generation, PreviewFrame.FromCapture(frame, overlays));
    }

    private PreviewRectangle MapFishingBox(FishingOverlayBox box)
    {
        string classKey = box.Kind switch
        {
            FishingOverlayKind.Shadow => box.Shadow switch
            {
                ShadowType.GoldenShadow => "golden_shadow",
                ShadowType.FiveFishSchool => "five_school",
                _ => "single_shadow"
            },
            FishingOverlayKind.Bobber => "bobber",
            FishingOverlayKind.AimRingSolid => "aim_ring_solid",
            FishingOverlayKind.AimRingDashed => "aim_ring_dashed",
            FishingOverlayKind.AimRingInvalid => "aim_ring_invalid",
            FishingOverlayKind.AimRing => box.AimState switch
            {
                AimRingState.SolidLocked => "aim_ring_solid",
                AimRingState.InvalidTerrain => "aim_ring_invalid",
                _ => "aim_ring_dashed"
            },
            FishingOverlayKind.WaterHook => "water_hook",
            FishingOverlayKind.Line => "fishing_line",
            FishingOverlayKind.LineSearch => "line_search",
            _ => string.Empty
        };
        var accent = box.Kind switch
        {
            FishingOverlayKind.AimRing or FishingOverlayKind.AimRingSolid or FishingOverlayKind.AimRingDashed or
            FishingOverlayKind.AimRingInvalid or FishingOverlayKind.WaterHook or FishingOverlayKind.Bobber => PreviewAccent.Secondary,
            FishingOverlayKind.LineSearch => PreviewAccent.Tertiary,
            _ => PreviewAccent.Primary
        };
        var (label, colorHex, isDashed) = VisionBoxStyles.DescribeClass(classKey, Text, box.Confidence > 0 ? box.Confidence : null);
        return new PreviewRectangle(box.ClientBounds, accent, label, colorHex, isDashed);
    }

    private PreviewRectangle MapRoiBox(System.Drawing.Size client)
    {
        var (label, colorHex, isDashed) = VisionBoxStyles.DescribeClass("line_search", Text);
        return new PreviewRectangle(CoordinateMapper.ToClientPixels(FishingPerception.TensionSearchROI, client),
            PreviewAccent.Tertiary, label, colorHex, isDashed);
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(StageText), nameof(StaminaText), nameof(TensionStatusText), nameof(ShadowStatusText));
    }
}
