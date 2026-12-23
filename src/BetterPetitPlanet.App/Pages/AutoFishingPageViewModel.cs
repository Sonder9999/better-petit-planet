using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Modules.AutoFishing;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class AutoFishingPageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, ShellAutomation automation, IConfigService config, IMapRevisionView cache, YOLOModelManager models)
    : ModulePageViewModel(text, lifetime, capture, host, AutoFishingModule.Id)
{
    private readonly System.Windows.Threading.Dispatcher _dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
    private bool _cacheSubscribed;
    private bool _modelsLoaded;
    private FishingTelemetry? _fishing;

    public ObservableCollection<string> AvailableModels { get; } = [];

    public string? SelectedModel
    {
        get => models.GetActiveModelFileName(VisionModelKeys.Fishing);
        set
        {
            if (IsRunning)
                return;
            string next = string.IsNullOrWhiteSpace(value) ? string.Empty : Path.GetFileName(value.Trim());
            var available = models.GetAvailableModels(VisionModelKeys.Fishing);
            if (!string.IsNullOrEmpty(next) &&
                !available.Any(m => string.Equals(m.FileName, next, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            if (string.Equals(config.Config.GetSelectedModel(VisionModelKeys.Fishing), next, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(models.GetActiveModelFileName(VisionModelKeys.Fishing), next, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            TryChange(() => config.Update(current => current.WithSelectedModel(VisionModelKeys.Fishing, next)));
            models.SetActiveModel(VisionModelKeys.Fishing, next);
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void RefreshModels()
    {
        ReloadModels(forceRefresh: true);
    }

    [RelayCommand]
    private void OpenModelsFolder()
    {
        try
        {
            string dir = models.YOLOModelsDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("OpenModelsFolderFailed ErrorType={0}", ex.GetType().Name);
        }
    }

    private void ReloadModels(bool forceRefresh)
    {
        var discovered = models.GetAvailableModels(VisionModelKeys.Fishing, forceRefresh);
        AvailableModels.Clear();
        foreach (var item in discovered)
            AvailableModels.Add(item.FileName);

        if (forceRefresh && IsStopped)
        {
            string? active = models.GetActiveModelFileName(VisionModelKeys.Fishing);
            if (!string.IsNullOrEmpty(active) &&
                !string.Equals(config.Config.GetSelectedModel(VisionModelKeys.Fishing), active, StringComparison.OrdinalIgnoreCase))
            {
                models.SetActiveModel(VisionModelKeys.Fishing, active);
            }
        }
        _modelsLoaded = true;
        OnPropertyChanged(nameof(SelectedModel));
    }
    public IReadOnlyList<LocalizedChoice<FishingReelAlgorithmDescriptor>> Algorithms { get; } =
        FishingReelAlgorithmRegistry.All.Select(algorithm => text.Choice(algorithm, algorithm.LocalizationKey)).ToArray();

    public IReadOnlyList<LocalizedChoice<FishingPatrolMode>> PatrolModes { get; } =
    [
        text.Choice(FishingPatrolMode.Fixed, "UI.Fishing.Patrol.Mode.Fixed"),
        text.Choice(FishingPatrolMode.CoastPatrol, "UI.Fishing.Patrol.Mode.CoastPatrol"),
        text.Choice(FishingPatrolMode.InlandLakePatrol, "UI.Fishing.Patrol.Mode.InlandLakePatrol")
    ];

    public LocalizedChoice<FishingPatrolMode> SelectedPatrolMode
    {
        get => PatrolModes.First(item => item.Value == config.Config.AutoFishing.PatrolMode);
        set
        {
            if (value is null || value == SelectedPatrolMode)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { PatrolMode = value.Value }
            }));
            OnPropertiesChanged(nameof(SelectedPatrolMode), nameof(IsPatrolMode));
        }
    }

    public bool IsPatrolMode => config.Config.AutoFishing.PatrolMode != FishingPatrolMode.Fixed;

    public IReadOnlyList<LocalizedChoice<FishingShadowPreference>> ShadowPreferences { get; } =
    [
        text.Choice(FishingShadowPreference.GoldenFirst, "UI.Fishing.ShadowPref.GoldenFirst"),
        text.Choice(FishingShadowPreference.GoldenOnly, "UI.Fishing.ShadowPref.GoldenOnly"),
        text.Choice(FishingShadowPreference.FiveFishFirst, "UI.Fishing.ShadowPref.FiveFishFirst")
    ];

    public LocalizedChoice<FishingShadowPreference> SelectedShadowPreference
    {
        get => ShadowPreferences.First(item => item.Value == config.Config.AutoFishing.GetShadowPreference());
        set
        {
            if (value is null || value == SelectedShadowPreference)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { ShadowFilter = value.Value.ToString() }
            }));
            OnPropertyChanged();
        }
    }

    public bool ContinuousLoop
    {
        get => config.Config.AutoFishing.ContinuousLoop;
        set
        {
            if (value == ContinuousLoop)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoFishing = current.AutoFishing with { ContinuousLoop = value }
            }));
            OnPropertyChanged();
        }
    }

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
            NotifyReelParameterProperties();
        }
    }

    private FishingReelParametersConfig EffectiveReelParameters => config.Config.AutoFishing.UseCustomReelParameters
        ? config.Config.AutoFishing.CustomReelParameters.Sanitize()
        : FishingReelAlgorithmRegistry.GetDefaultParameters(SelectedAlgorithm.Value.Id);

    public bool UseCustomReelParameters
    {
        get => config.Config.AutoFishing.UseCustomReelParameters;
        set
        {
            if (value == UseCustomReelParameters)
                return;
            TryChange(() => config.Update(current =>
            {
                var nextParams = value && !current.AutoFishing.UseCustomReelParameters
                    ? FishingReelAlgorithmRegistry.GetDefaultParameters(
                        FishingReelAlgorithmRegistry.ParseConfigKey(current.AutoFishing.ReelMode))
                    : current.AutoFishing.CustomReelParameters;
                return current with
                {
                    AutoFishing = current.AutoFishing with
                    {
                        UseCustomReelParameters = value,
                        CustomReelParameters = nextParams
                    }
                };
            }));
            OnPropertyChanged();
            NotifyReelParameterProperties();
        }
    }

    public int StartupHoldMs
    {
        get => EffectiveReelParameters.StartupHoldMs;
        set => UpdateCustomReelParameters(p => p with { StartupHoldMs = value });
    }

    public int Round1MinRedMs
    {
        get => EffectiveReelParameters.Round1MinRedMs;
        set => UpdateCustomReelParameters(p => p with { Round1MinRedMs = value, Round1MaxRedMs = Math.Max(value, p.Round1MaxRedMs) });
    }

    public int Round1MaxRedMs
    {
        get => EffectiveReelParameters.Round1MaxRedMs;
        set => UpdateCustomReelParameters(p => p with { Round1MaxRedMs = value, Round1MinRedMs = Math.Min(value, p.Round1MinRedMs) });
    }

    public int LateMinRedMs
    {
        get => EffectiveReelParameters.LateMinRedMs;
        set => UpdateCustomReelParameters(p => p with { LateMinRedMs = value, LateMaxRedMs = Math.Max(value, p.LateMaxRedMs) });
    }

    public int LateMaxRedMs
    {
        get => EffectiveReelParameters.LateMaxRedMs;
        set => UpdateCustomReelParameters(p => p with { LateMaxRedMs = value, LateMinRedMs = Math.Min(value, p.LateMinRedMs) });
    }

    public int YellowPreemptMs
    {
        get => EffectiveReelParameters.YellowPreemptMs;
        set => UpdateCustomReelParameters(p => p with { YellowPreemptMs = value });
    }

    public int PulseReleaseMs
    {
        get => EffectiveReelParameters.PulseReleaseMs;
        set => UpdateCustomReelParameters(p => p with { PulseReleaseMs = value });
    }

    public int PulseTapMs
    {
        get => EffectiveReelParameters.PulseTapMs;
        set => UpdateCustomReelParameters(p => p with { PulseTapMs = value });
    }

    public bool UseStallGate
    {
        get => EffectiveReelParameters.UseStallGate;
        set => UpdateCustomReelParameters(p => p with { UseStallGate = value });
    }

    [RelayCommand]
    private void ResetReelParameters()
    {
        var defaults = FishingReelAlgorithmRegistry.GetDefaultParameters(SelectedAlgorithm.Value.Id);
        TryChange(() => config.Update(current => current with
        {
            AutoFishing = current.AutoFishing with { CustomReelParameters = defaults }
        }));
        NotifyReelParameterProperties();
    }

    private void UpdateCustomReelParameters(Func<FishingReelParametersConfig, FishingReelParametersConfig> edit)
    {
        if (!UseCustomReelParameters)
            return;
        TryChange(() => config.Update(current => current with
        {
            AutoFishing = current.AutoFishing with
            {
                CustomReelParameters = edit(current.AutoFishing.CustomReelParameters.Sanitize()).Sanitize()
            }
        }));
        NotifyReelParameterProperties();
    }

    private void NotifyReelParameterProperties() => OnPropertiesChanged(
        nameof(UseCustomReelParameters),
        nameof(StartupHoldMs), nameof(Round1MinRedMs), nameof(Round1MaxRedMs),
        nameof(LateMinRedMs), nameof(LateMaxRedMs), nameof(YellowPreemptMs),
        nameof(PulseReleaseMs), nameof(PulseTapMs), nameof(UseStallGate));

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

    public string StageText => _fishing is { PatrolMode: not FishingPatrolMode.Fixed, PatrolPhase: not FishingPatrolPhase.Fixed } patrol
        ? Text.Get($"UI.Fishing.Patrol.Phase.{patrol.PatrolPhase}")
        : Text.Get($"UI.Fishing.Stage.{_fishing?.Stage ?? FishingStage.Idle}");
    public string StaminaText => automation.DescribeStamina(Text);
    public string IslandCacheSummaryText => cache.Current?.Diagnostics is { } d
        ? (d.HasFishingLayer
            ? Text.Get("UI.Map.CacheWater", ("valid", d.ValidFishingBodies), ("total", d.TotalWaterBodies), ("fish", d.TotalFishingSpawnCells))
            : Text.Get("UI.Map.CacheMissingFishing"))
        : Text.Get("UI.IslandCache.NotLoaded");

    protected override Task OnVisitAsync(CancellationToken token)
    {
        if (!_cacheSubscribed)
        {
            _cacheSubscribed = true;
            cache.Changed += _ => _dispatcher.InvokeAsync(() => OnPropertyChanged(nameof(IslandCacheSummaryText)));
        }
        if (!_modelsLoaded)
            ReloadModels(forceRefresh: false);
        else
            OnPropertyChanged(nameof(SelectedModel));
        OnPropertiesChanged(nameof(StaminaText), nameof(IslandCacheSummaryText));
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
                ShadowType.GoldenShadow => FishingModelClasses.GoldenShadow,
                ShadowType.FiveFishSchool => FishingModelClasses.FiveSchool,
                _ => FishingModelClasses.SingleShadow
            },
            FishingOverlayKind.Bobber => FishingModelClasses.Bobber,
            FishingOverlayKind.AimRingSolid => FishingModelClasses.AimRingSolid,
            FishingOverlayKind.AimRingDashed => FishingModelClasses.AimRingDashed,
            FishingOverlayKind.AimRingInvalid => "aim_ring_invalid",
            FishingOverlayKind.AimRing => box.AimState switch
            {
                AimRingState.SolidLocked => FishingModelClasses.AimRingSolid,
                AimRingState.InvalidTerrain => "aim_ring_invalid",
                _ => FishingModelClasses.AimRingDashed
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
        OnPropertiesChanged(nameof(StageText), nameof(StaminaText), nameof(TensionStatusText), nameof(ShadowStatusText), nameof(IslandCacheSummaryText));
    }
}
