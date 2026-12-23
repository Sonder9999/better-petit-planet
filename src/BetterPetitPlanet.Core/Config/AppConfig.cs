using System.ComponentModel;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Core.Config;

public sealed record AppConfig
{
    public const int CurrentSchemaVersion = 5;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public GeneralConfig General { get; init; } = new();
    public AutoFishingConfig AutoFishing { get; init; } = new();
    public AutoPickConfig AutoPick { get; init; } = new();
    public AutoDialogueConfig AutoDialogue { get; init; } = new();
    public QuickCatchConfig Beachcombing { get; init; } = new();
    public QuickCatchConfig BugCatching { get; init; } = new();
    public RhythmGameConfig RhythmGame { get; init; } = new();
    public MapScannerConfig MapScanner { get; init; } = new();
    public AutoInstrumentConfig AutoInstrument { get; init; } = new();
    public MarketConfig Market { get; init; } = new();
    public UpdateConfig Update { get; init; } = new();
    public HotkeyConfig Hotkey { get; init; } = new();
    public StaminaConfig Stamina { get; init; } = new();
    public NavigationConfig Navigation { get; init; } = new();
    public MinimapConfig Minimap { get; init; } = new();
    public GameClientRegion ActiveClientRegion { get; init; } = GameClientRegion.CN;
    public GameClientProfiles ClientProfiles { get; init; } = new();
    public GameKeyBindings GameKeys { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? VisionModels { get; init; }

    public GameClientProfile GetActiveClientProfile() => ClientProfiles.GetProfile(ActiveClientRegion);

    /// <summary>
    /// Resolves the configured ONNX model filename for any logical model key (e.g. "fishing", "tree", "flower").
    /// Falls back to <see cref="AutoFishingConfig.ModelFileName"/> for legacy fishing configs.
    /// </summary>
    public string? GetSelectedModel(string modelKey)
    {
        if (string.IsNullOrWhiteSpace(modelKey))
            return null;

        if (VisionModels is not null)
        {
            foreach (var (key, value) in VisionModels)
            {
                if (string.Equals(key, modelKey, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        if (string.Equals(modelKey, "fishing", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(AutoFishing.ModelFileName))
        {
            return AutoFishing.ModelFileName.Trim();
        }

        return null;
    }

    /// <summary>
    /// Returns an updated config with the selected ONNX model filename for <paramref name="modelKey"/>.
    /// Keeps <see cref="AutoFishingConfig.ModelFileName"/> synchronized when updating the "fishing" key.
    /// </summary>
    public AppConfig WithSelectedModel(string modelKey, string? fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelKey);
        string key = modelKey.Trim();
        string normalized = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName.Trim());

        var builder = System.Collections.Immutable.ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        if (VisionModels is not null)
        {
            foreach (var (k, v) in VisionModels)
            {
                if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                    builder[k.Trim()] = Path.GetFileName(v.Trim());
            }
        }

        if (string.IsNullOrEmpty(normalized))
            builder.Remove(key);
        else
            builder[key] = normalized;

        var next = this with
        {
            VisionModels = builder.Count > 0 ? builder.ToImmutable() : null
        };

        if (string.Equals(key, "fishing", StringComparison.OrdinalIgnoreCase))
        {
            next = next with
            {
                AutoFishing = next.AutoFishing with { ModelFileName = normalized }
            };
        }

        return next;
    }
}

public enum CaptureMode
{
    WGC,
    PrintWindow
}

public enum UITheme { Warm, Dark, Auto }

public sealed record GeneralConfig
{
    public const string DefaultUILanguage = "zh-Hans";

    [JsonPropertyName("UiLanguage")]
    public string UILanguage { get; init; } = DefaultUILanguage;
    public UITheme UITheme { get; init; }
    public CaptureMode CaptureMode { get; init; } = CaptureMode.WGC;
    [JsonPropertyName("EnableHdrToSdr")]
    public bool EnableHDRToSDR { get; init; }
    [JsonPropertyName("DirectMlDeviceId")]
    public int DirectMLDeviceId { get; init; }
    public string? GameExecutablePath { get; init; }
    public bool BlueprintGuideDisclaimerAccepted { get; init; }
    public bool EnableBlueprintGuide { get; init; } = true;
    public bool EnableHomeDynamicBackground { get; init; } = true;
    public bool AutoStartCapture { get; init; }
    public bool EnableLiveOverlay { get; init; } = true;
    public string LogLevel { get; init; } = "Information";
    public bool EnableDiagnosticArtifacts { get; init; }
    public double? RadarXRatio { get; init; }
    public double? RadarYRatio { get; init; }
}

public sealed record FishingReelParametersConfig
{
    public int StartupHoldMs { get; init; } = 350;
    public int Round1MinRedMs { get; init; } = 60;
    public int Round1MaxRedMs { get; init; } = 220;
    public int LateMinRedMs { get; init; } = 20;
    public int LateMaxRedMs { get; init; } = 65;
    public bool UseStallGate { get; init; } = true;
    public int YellowPreemptMs { get; init; } = 280;
    public int PulseReleaseMs { get; init; } = 50;
    public int PulseTapMs { get; init; } = 70;

    public FishingReelParametersConfig Sanitize()
    {
        int r1Min = Math.Clamp(Round1MinRedMs, 0, 500);
        int r1Max = Math.Clamp(Round1MaxRedMs, r1Min, 600);
        int lateMin = Math.Clamp(LateMinRedMs, 0, 500);
        int lateMax = Math.Clamp(LateMaxRedMs, lateMin, 600);
        return new()
        {
            StartupHoldMs = Math.Clamp(StartupHoldMs, 100, 1000),
            Round1MinRedMs = r1Min,
            Round1MaxRedMs = r1Max,
            LateMinRedMs = lateMin,
            LateMaxRedMs = lateMax,
            UseStallGate = UseStallGate,
            YellowPreemptMs = Math.Clamp(YellowPreemptMs, 0, 800),
            PulseReleaseMs = Math.Clamp(PulseReleaseMs, 20, 200),
            PulseTapMs = Math.Clamp(PulseTapMs, 20, 200)
        };
    }
}

public enum FishingPatrolMode { Fixed, CoastPatrol, InlandLakePatrol }

public enum FishingPatrolPlannerMode { Legacy, SpotTour }

public sealed record CoastRoutingConfig
{
    public double TurnPenaltySec { get; init; } = 0.45;
    public double TightClearanceM { get; init; } = 0.25;
    public double ReefPenaltySec { get; init; } = 0.30;
    public double SecondRowPenaltySec { get; init; } = 0.25;
    public double ThirdRowPenaltySec { get; init; } = 0.90;
    public double InlandPenaltySec { get; init; } = 2.60;
    public double StraightSprintCells { get; init; } = 8;
}

public sealed record CoastApproachConfig
{
    public double MaxOffsetCells { get; init; } = 4.5;
    public float MinConfidence { get; init; } = 0.68f;
    public double MinX { get; init; } = 0.10;
    public double MaxX { get; init; } = 0.90;
    public double MinY { get; init; } = 0.01;
    public double MaxY { get; init; } = 0.64;
    public double MaxDistance { get; init; } = 0.62;
    public double RetryDistance { get; init; } = 0.54;
    public int ConfirmFrames { get; init; } = 2;
    public int ConfirmWindowMs { get; init; } = 950;
    public int LateralMs { get; init; } = 340;
    public int ForwardMs { get; init; } = 380;
    public int FarForwardMs { get; init; } = 500;
    public int AimRetryMs { get; init; } = 420;
}

public sealed record FishingReelConfig
{
    public int WheelMaxWhitePx1080p { get; init; } = 9500;
    public int WaitAwayStartMs { get; init; } = 8500;
    public double WaitAwayDistance { get; init; } = 0.145;
    public int WaitAwaySamples { get; init; } = 4;
    public double WaitApproachDelta { get; init; } = 0.01;
}

public sealed record FishingWatchdogConfig
{
    public int SpotFailureLimit { get; init; } = 2;
    public int ConsecutiveSkipLimit { get; init; } = 5;
    public int RegionalNoPathLimit { get; init; } = 3;
    public double NoPathRadiusCells { get; init; } = 8;
    public int StuckRecoveryLimit { get; init; } = 5;
    public double StuckRadiusCells { get; init; } = 6;
    public double AlignedWaterEdgeY { get; init; } = 0.36;
    public int MissingWaterFrames { get; init; } = 2;
    public double MissingCoastEdgeY { get; init; } = 0.04;
    public double MissingTopOceanFraction { get; init; } = 0.04;
    public double MinimumWaterFraction { get; init; } = 0.025;
    public int WaterColorContrast { get; init; } = 12;
    public int ShallowGreenContrast { get; init; } = 56;
    public int DuskGreenContrast { get; init; } = 28;
    public int DuskGreenMax { get; init; } = 110;
    public double ShallowBlueRatio { get; init; } = 0.54;
    public double WaterSampleNear { get; init; } = 0.08;
    public double WaterSampleFar { get; init; } = 0.32;
    public double WaterSampleHalfWidth { get; init; } = 0.13;
}

public sealed record FishingTourConfig
{
    public FishingPatrolPlannerMode PatrolPlanner { get; init; } = FishingPatrolPlannerMode.SpotTour;
    public double DefaultViewYawInland { get; init; } = 0;
    public bool SideCastAllowed { get; init; } = false;
    public double MaxCastDropM { get; init; } = 0.45;
    public double CastReachM { get; init; } = 3.6;
    public int SidestepReachCells { get; init; } = 1;
    public double BodyCoverageTarget { get; init; } = 0.85;
    public int SmallPondCells { get; init; } = 30;
    public double SmallPondSingleSpotTarget { get; init; } = 0.7;
    public int BankRadiusCells { get; init; } = 2;
    public double RearCliffPenaltySec { get; init; } = 12;
    public double StopOverheadSec { get; init; } = 1.5;
    public double PointArriveToleranceCells { get; init; } = 1.15;
    public double SprintMinDistanceCells { get; init; } = 10;
    public int TransferWaypointCells { get; init; } = 10;
    public int ExactClusterLimit { get; init; } = 10;
    public int TourImprovementPasses { get; init; } = 8;
    public double SweepElongation { get; init; } = 4;
    public int SweepMinLengthCells { get; init; } = 10;
    public double CoastSimplifyCells { get; init; } = 2;
    public double CoastScanStrideCells { get; init; } = 10;
    public double CoastResumeRadiusCells { get; init; } = 6;
    public double CoastFootprintCells { get; init; } = 14;
    public double CoastMinStopSpacingCells { get; init; } = 6;
    public double LayerChangeSec { get; init; } = 3.0;
    public double EmptyCooldownSec { get; init; } = 60;
    public double NoProgressSec { get; init; } = 25;
    public double ReplanDriftCells { get; init; } = 3;
    public int SelectorTimeLimitMs { get; init; } = 1500;
    public CoastRoutingConfig CoastRouting { get; init; } = new();
    public CoastApproachConfig CoastApproach { get; init; } = new();
    public FishingReelConfig Reel { get; init; } = new();
    public FishingWatchdogConfig Watchdog { get; init; } = new();
}

public sealed record AutoFishingConfig
{
    public FishingPatrolMode PatrolMode { get; init; } = FishingPatrolMode.Fixed;
    public bool ContinuousLoop { get; init; } = true;
    public FishingTourConfig Tour { get; init; } = new();
    public string ReelMode { get; init; } = "YellowPreempt";
    public bool UseCustomReelParameters { get; init; }
    public FishingReelParametersConfig CustomReelParameters { get; init; } = new();
    public bool AutoCastEnabled { get; init; } = true;
    public bool AutoHookOnBiteEnabled { get; init; } = true;
    public bool EnableLineRegionLock { get; init; } = true;
    public bool EnableShadowDetection { get; init; } = true;
    public string ShadowFilter { get; init; } = nameof(FishingShadowPreference.GoldenFirst);
    public string ModelFileName { get; init; } = string.Empty;
    public int SolidLockConfirmMs { get; init; } = 45;
    public int CastFlightGraceMs { get; init; } = 350;
    public int WaitBiteTimeoutMs { get; init; } = 18_000;

    public FishingShadowPreference GetShadowPreference()
    {
        if (Enum.TryParse<FishingShadowPreference>(ShadowFilter, ignoreCase: true, out var preference) &&
            Enum.IsDefined(preference))
            return preference;

        // Accept the values stored by the previous fishing settings page.
        return ShadowFilter switch
        {
            "仅金色鱼影" => FishingShadowPreference.GoldenOnly,
            "五条小鱼群优先" => FishingShadowPreference.FiveFishFirst,
            _ => FishingShadowPreference.GoldenFirst
        };
    }
}

public enum FishingShadowPreference { GoldenFirst, GoldenOnly, FiveFishFirst }

public enum AutoPickTriggerMode { Smart, SingleTap, AlwaysHold }

public sealed record AutoPickConfig
{
    public AutoPickTriggerMode TriggerMode { get; init; } = AutoPickTriggerMode.Smart;
    public bool Enabled { get; init; }
    public int PressDurationMs { get; init; } = 40;
    public int CooldownMs { get; init; } = 50;
    public bool RecognizeItemNames { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? WhitelistKeywords { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? BlacklistKeywords { get; init; }
}

public sealed record AutoDialogueConfig
{
    public bool Enabled { get; init; }
    public int ClickIntervalMs { get; init; } = 220;
}

public sealed record QuickCatchConfig
{
    public bool AutoSwitchTool { get; init; }
}

public sealed record RhythmGameConfig
{
    public bool SendInputEnabled { get; init; }
    public bool UseProcessLoopback { get; init; } = true;
    public bool FirstBeatRecoveryEnabled { get; init; } = true;
    public int LatencyOffsetMs { get; init; }
    public int HoldMilliseconds { get; init; } = 35;
    public double SceneThreshold { get; init; } = 0.80;
    [Browsable(false)]
    public bool AutoToolSwitch { get; init; }
}

public enum NameplateColor { White, Blue }

public sealed record MapScannerConfig
{
    public NameplateColor NameplateColor { get; init; } = NameplateColor.White;
    public int HorizontalHoldMs { get; init; } = 55;
    public int VerticalHoldMs { get; init; } = 50;
    public int PostMoveSettleMs { get; init; } = 400;
    public int CornerSeekHoldMs { get; init; } = 500;
    public int CornerSeekMaxSteps { get; init; } = 14;
    public int ClickHoverMs { get; init; } = 50;
    public int TargetZoomClicks { get; init; } = 8;
    public int MaxRows { get; init; } = 24;
    public int MaxCols { get; init; } = 26;
    public double StallMadThreshold { get; init; } = 2;
    public int StallConfirmSteps { get; init; } = 2;
    public double PhaseResponseMin { get; init; } = 0.55;
    public int GridCellPx { get; init; } = 24;
    public bool EnableChunkGridRectification { get; init; } = true;
    public bool KeepScanCaptureImages { get; init; } = true;
}

public sealed record MarketConfig
{
    public bool OnlyWithVisitCode { get; init; }
    public bool HideStalePeriod { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CookieFilePath { get; init; }
    // Retained for installations migrating an older inline login.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CookieHeader { get; init; }

    public override string ToString() =>
        $"{nameof(MarketConfig)} {{ OnlyWithVisitCode = {OnlyWithVisitCode}, HideStalePeriod = {HideStalePeriod} }}";
}

public sealed record UpdateConfig
{
    public bool Enabled { get; init; } = false;
    public string Channel { get; init; } = "stable";
    public bool BackgroundChecksEnabled { get; init; } = false;
    public double CheckIntervalHours { get; init; } = 6;
    public bool AutoApplyDataPack { get; init; }
    public bool UseMirrors { get; init; } = true;
    public string? CustomMirror { get; init; }
    public string? ManifestSource { get; init; }
}

public sealed record HotkeyConfig
{
    public const ushort EmergencyStopKey = 0x7B;
    public string EmergencyStop { get; } = "F12";

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal IReadOnlyDictionary<string, HotkeyChord?>? ModuleBindings { get; init; }
}

[Flags]
public enum HotkeyModifiers { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Windows = 8 }

public readonly record struct HotkeyChord(ushort Key, HotkeyModifiers Modifiers = HotkeyModifiers.None);

public sealed record StaminaConfig
{
    public bool AutoEatEnabled { get; init; }
    public int AutoEatDelayMs { get; init; } = 3_000;
    public int EatCooldownMs { get; init; } = 10_000;
}

/// <summary>
/// Resolution-independent raw mouse-count camera calibration for 3D navigation.
/// In-game 3D camera yaw/pitch is driven by raw relative mouse counts rather than screen pixels.
/// </summary>
public sealed record CameraCalibrationConfig
{
    public const double DefaultRawCountsPerDeg = 18.6505;
    public const int DefaultYawStepCounts = 20;
    public const int DefaultPitchStepCounts = 26;

    public double RawCountsPerDeg { get; init; } = DefaultRawCountsPerDeg;
    public int YawStepCounts { get; init; } = DefaultYawStepCounts;
    public int PitchStepCounts { get; init; } = DefaultPitchStepCounts;
    public int YawSign { get; init; } = 1;
    public double YawIntervalMs { get; init; } = 8.0;
    public double PitchIntervalMs { get; init; } = 23.0;
    public double SensitivityScale { get; init; } = 1.0;
    public double ClickHoldMs { get; init; } = 55.0;

    public double EffectiveCountsPerDeg =>
        (double.IsFinite(RawCountsPerDeg) && RawCountsPerDeg > 0 ? RawCountsPerDeg : DefaultRawCountsPerDeg) *
        Math.Clamp(double.IsFinite(SensitivityScale) ? SensitivityScale : 1.0, 0.2, 5.0);

    public double DegreesPerRawCount => 1.0 / EffectiveCountsPerDeg;

    public int EffectiveYawStepCounts => Math.Clamp(YawStepCounts, 1, 200);

    public int EffectivePitchStepCounts => Math.Clamp(PitchStepCounts, 1, 200);

    public int EffectiveYawSign => YawSign < 0 ? -1 : 1;

    public CameraCalibrationConfig Sanitize() => new()
    {
        RawCountsPerDeg = double.IsFinite(RawCountsPerDeg) && RawCountsPerDeg is >= 1.0 and <= 200.0
            ? RawCountsPerDeg
            : DefaultRawCountsPerDeg,
        YawStepCounts = Math.Clamp(YawStepCounts, 1, 200),
        PitchStepCounts = Math.Clamp(PitchStepCounts, 1, 200),
        YawSign = YawSign < 0 ? -1 : 1,
        YawIntervalMs = double.IsFinite(YawIntervalMs) ? Math.Clamp(YawIntervalMs, 0.0, 100.0) : 8.0,
        PitchIntervalMs = double.IsFinite(PitchIntervalMs) ? Math.Clamp(PitchIntervalMs, 0.0, 100.0) : 23.0,
        SensitivityScale = double.IsFinite(SensitivityScale) ? Math.Clamp(SensitivityScale, 0.2, 5.0) : 1.0,
        ClickHoldMs = double.IsFinite(ClickHoldMs) ? Math.Clamp(ClickHoldMs, 15.0, 200.0) : 55.0
    };
}

public sealed record NavigationConfig
{
    public CameraCalibrationConfig Camera { get; init; } = new();
    public double AnchorIntervalMeters { get; init; } = 25.0;
    public int ObstacleConfirmationCount { get; init; } = 2;
    public double AnchorDistanceInlandM { get; init; } = 45.0;
    public double AnchorDistanceCoastM { get; init; } = 80.0;
    public int CameraSettleMaxMs { get; init; } = 500;
    public int CameraSampleIntervalMs { get; init; } = 33;
    public double CameraStableMeanDifference { get; init; } = 2.0;
    public int CameraStableFrames { get; init; } = 2;
    public string? ExpectedPlayerName { get; init; }
    public bool ToggleLoadGridForCalibration { get; init; }
}

public enum MinimapBaseLayer { Cache, Scan, Hybrid }

public enum MinimapViewMode { FullIsland, FollowPlayer }

public sealed record MinimapConfig
{
    public bool ShowFloatingHUD { get; init; }
    public MinimapBaseLayer BaseLayer { get; init; } = MinimapBaseLayer.Cache;
    public MinimapViewMode ViewMode { get; init; } = MinimapViewMode.FullIsland;
    public double FollowRadiusCells { get; init; } = 30.0;
    public double HUDOpacity { get; init; } = 0.92;

    public MinimapConfig Sanitize() => this with
    {
        BaseLayer = Enum.IsDefined(BaseLayer) ? BaseLayer : MinimapBaseLayer.Cache,
        ViewMode = Enum.IsDefined(ViewMode) ? ViewMode : MinimapViewMode.FullIsland,
        FollowRadiusCells = double.IsFinite(FollowRadiusCells) ? Math.Clamp(FollowRadiusCells, 10.0, 120.0) : 30.0,
        HUDOpacity = double.IsFinite(HUDOpacity) ? Math.Clamp(HUDOpacity, 0.35, 1.0) : 0.92
    };
}
