using System.Collections.Generic;
using System.Runtime.Serialization;
using Newtonsoft.Json;

namespace BetterPetitPlanet.Core.Config;

public sealed class AppConfig
{
    public MusicOverlayConfig MusicOverlay { get; set; } = new();
    public GeneralConfig General { get; set; } = new();
    public AutoPickConfig AutoPick { get; set; } = new();
    public AutoDialogueConfig AutoDialogue { get; set; } = new();
    public MusicConfig Music { get; set; } = new();
    public HotkeyConfig Hotkey { get; set; } = new();
    public RhythmGameConfig RhythmGame { get; set; } = new();
    public MapScannerConfig MapScanner { get; set; } = new();
    public FishingConfig Fishing { get; set; } = new();
    public NavigationConfig Nav { get; set; } = new();
    public AutoFishingConfig AutoFishing { get; set; } = new();
    public BeachcombingConfig Beachcombing { get; set; } = new();
    public MarketConfig Market { get; set; } = new();
    public MinimapConfig Minimap { get; set; } = new();

    [OnDeserialized]
    internal void MigrateStaminaSetting(StreamingContext context)
    {
        General ??= new();
        AutoFishing ??= new();
        Fishing ??= new();
        Nav ??= new();
        Beachcombing ??= new();
        Minimap ??= new();
        if (AutoFishing.UsedBlue || Beachcombing.UsedBlue)
            General.SelectedColor ??= NameplateColor.Blue;
        General.StaminaSetting ??= AutoFishing.LegacyStaminaSetting;
    }
}

[JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
public enum MinimapBaseLayer
{
    Cache = 0,
    ScanAtlas = 1
}

[JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
public enum MinimapViewMode
{
    FullIsland = 0,
    FollowPlayer = 1
}

public sealed class MinimapConfig
{
    public bool ShowFloatingHud { get; set; } = false;
    public MinimapBaseLayer BaseLayer { get; set; } = MinimapBaseLayer.Cache;
    public MinimapViewMode ViewMode { get; set; } = MinimapViewMode.FullIsland;
    public double FollowRadiusCells { get; set; } = 30.0;
    public int HudSizePx { get; set; } = 248;
    public double HudOpacity { get; set; } = 0.92;
    /// <summary>用户拖动后的小地图相对水平位置（0.0~1.0，null 使用默认左下角偏上位置）。</summary>
    public double? HudPosXRatio { get; set; }
    /// <summary>用户拖动后的小地图相对垂直位置（0.0~1.0，null 使用默认左下角偏上位置）。</summary>
    public double? HudPosYRatio { get; set; }
}

public sealed class BeachcombingConfig
{
    public string PatrolRoute { get; set; } = "手动跑图 + 高亮标瞬发";
    [JsonProperty("RequireBlueLocalNameplate")]
    private bool LegacyBlue { set => UsedBlue = value; }
    internal bool UsedBlue { get; private set; }
    public bool AutoSwitchClampEnabled { get; set; } = false;
}

public sealed class AutoFishingConfig
{
    public string PatrolMode { get; set; } = "Stationary";
    [JsonProperty("RequireBlueLocalNameplate")]
    private bool LegacyBlue { set => UsedBlue = value; }
    internal bool UsedBlue { get; private set; }
    public int PatrolNoFishTimeoutSeconds { get; set; } = 10;
    public int PatrolStopTimeoutSeconds { get; set; } = 180;
    /// <summary>收杆算法标识（YellowPreempt / StrictMotionGate / OpticalFlowGate / RedGraceFast / AdaptiveRound / LongGraceYellowResume）。</summary>
    public string ReelMode { get; set; } = "YellowPreempt";
    public bool AutoEquipRodEnabled { get; set; } = false;
    public bool AutoCastEnabled { get; set; } = true;
    /// <summary>锁定鱼影后延迟多少毫秒触发抛竿（0~10000ms，用户可自由配置）。</summary>
    public int AutoCastDelayMs { get; set; } = 45;
    public bool AutoHookOnBiteEnabled { get; set; } = true;
    public bool EnableLineRegionLock { get; set; } = true;
    public bool EnableShadowDetection { get; set; } = true;
    public string ShadowFilter { get; set; } = "金色优先 + 全钓";
    /// <summary>用户选择的钓鱼 ONNX 模型文件名（留空则自动选择目录中优先级最高的兼容模型）。</summary>
    public string ModelFileName { get; set; } = string.Empty;

    // Read old profiles without writing a second toggle on the next save.
    internal bool? LegacyStaminaSetting { get; private set; }
    [JsonProperty("StaminaGuardEnabled")]
    private bool? LegacyStaminaGuardEnabled { set => LegacyStaminaSetting = value; }
}

public sealed class MapScannerConfig
{
    public string ResolutionPreset { get; set; } = "Auto";
    public string OpenMapKey { get; set; } = "M";
    public string PanUpKey { get; set; } = "W";
    public string PanDownKey { get; set; } = "S";
    public string PanLeftKey { get; set; } = "A";
    public string PanRightKey { get; set; } = "D";
    public int HorizontalHoldMs { get; set; } = 55;
    public int VerticalHoldMs { get; set; } = 50;
    public int PostMoveSettleMs { get; set; } = 400;
    public int CornerSeekHoldMs { get; set; } = 500;
    public int CornerSeekMaxSteps { get; set; } = 14;
    public int ClickHoverMs { get; set; } = 50;
    public int TargetZoomClicks { get; set; } = 8;
    public int MaxRows { get; set; } = 24;
    public int MaxCols { get; set; } = 26;
    public double StallMadThreshold { get; set; } = 2.0;
    public int StallConfirmSteps { get; set; } = 2;
    public double PhaseResponseMin { get; set; } = 0.55;
    public int GridCellPx { get; set; } = 24;
    public bool EnableChunkGridRectification { get; set; } = true;
    /// <summary>是否在「大地图扫描/离线重拼」时同时联动融合游戏本地缓存（默认关闭；本地缓存导出与生态诊断已独立，无需开启此项）。</summary>
    public bool ExposeDevCacheFusion { get; set; } = false;
    /// <summary>单独导出本地缓存为 PetitMaker v3 存档时，是否一并导出建筑占位与全岛占格标注。</summary>
    public bool IncludeFootprintsInCacheExport { get; set; } = true;
    /// <summary>地图扫描成功后是否保留本次原始切片图（每个 UID 仅保留最新 1 份；关闭则在拼图成功后立即清理；扫描失败始终保留最新 1 份待下次成功后清理）。</summary>
    public bool KeepScanCaptureImages { get; set; } = true;
}

public sealed class RhythmGameConfig
{
    public bool SendInputEnabled { get; set; } = false;
    public bool UseProcessLoopback { get; set; } = true;
    public bool FirstBeatRecoveryEnabled { get; set; } = true;
    public int LatencyOffsetMs { get; set; } = 0;
    public int HoldMilliseconds { get; set; } = 35;
    public double SceneThreshold { get; set; } = 0.80;
}

[JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
public enum NameplateColor { White, Blue }

public sealed class GeneralConfig
{
    internal NameplateColor? SelectedColor { get; set; }
    public NameplateColor NameplateColor
    {
        get => SelectedColor ?? NameplateColor.White;
        set => SelectedColor = value;
    }

    public string ProcessName { get; set; } = "PetitPlanet.exe";
    public string GameExecutablePath { get; set; } = string.Empty;
    public bool AutoStartGame { get; set; } = false;
    /// <summary>打开程序时自动尝试开启一次画面捕获（默认关闭；手动停止后不会在后台自动重启）。</summary>
    public bool AutoStartCapture { get; set; } = false;
    public string CaptureMode { get; set; } = "WindowsGraphicsCapture";
    public bool RunInBackground { get; set; } = false;
    /// <summary>Cooperative shutdown waiting budget; native calls cannot be forcibly canceled.</summary>
    public int ShutdownBudgetMs { get; set; } = 2000;
    /// <summary>UI theme mode: Auto, Dark, or Light.</summary>
    public string ThemeMode { get; set; } = "Light";
    /// <summary>Automatically switch Light (07:00-19:00) and Dark (19:00-07:00).</summary>
    public bool AutoSwitchThemeByTime { get; set; } = false;
    /// <summary>Window backdrop material: Mica, Acrylic, or None.</summary>
    public string WindowBackdrop { get; set; } = "Mica";
    /// <summary>Whether to display Beta experimental feature pages in navigation.</summary>
    public bool ShowBetaFeatures { get; set; } = true;
    /// <summary>Compact Starward window mode (960x600 with 64px collapsed icon rail).</summary>
    public bool CompactWindowMode { get; set; } = false;
    /// <summary>
    /// Whether to play the HoYoPlay launcher 1080p animated background video on HomePage
    /// via WinRT MediaPlayer + D3D11/D3D9Ex GPU pipeline.
    /// </summary>
    public bool EnableHomeDynamicBackground { get; set; } = false;
    /// <summary>Check for updates automatically when opening settings or starting the app.</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>Use domestic GitHub mirror acceleration when checking or downloading updates.</summary>
    public bool UseUpdateMirror { get; set; } = true;
    /// <summary>Optional override URL or local path for manifest.json (empty uses GitHub latest release).</summary>
    public string CustomManifestUrl { get; set; } = string.Empty;
    /// <summary>Version skipped by user in startup update prompt.</summary>
    public string SkippedUpdateVersion { get; set; } = string.Empty;
    /// <summary>Preferred DirectML GPU adapter index for ONNX inference (OCR / YOLO).</summary>
    public int DirectMlDeviceId { get; set; } = 0;
    /// <summary>Whether to render a transparent click-through detection-box overlay on top of the game window.</summary>
    public bool EnableScreenVisionOverlay { get; set; } = false;
    internal bool? StaminaSetting { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public bool StaminaGuardEnabled
    {
        get => StaminaSetting ?? true;
        set => StaminaSetting = value;
    }
    /// <summary>Delay in milliseconds after detecting zero stamina before pressing Z to eat food.</summary>
    public int AutoEatDelayMs { get; set; } = 3000;
    /// <summary>Whether the user has acknowledged the read-only local cache notice before entering Blueprint Guide.</summary>
    public bool BlueprintGuideDisclaimerAccepted { get; set; } = false;
    /// <summary>Application log verbosity: Verbose, Debug, Information (default), Warning, Error.</summary>
    public string LogLevel { get; set; } = "Information";
    /// <summary>Opt-in developer/diagnostic artifact capture (fishing sample frames, navigation/backpack diagnostics, clean shutdown dumps). Default false for end users.</summary>
    public bool EnableDiagnosticArtifacts { get; set; } = false;
}

public enum AutoPickTriggerMode
{
    SingleTap = 0,
    AlwaysHold = 1,
    Smart = 2
}

public sealed class AutoPickConfig
{
    public static readonly IReadOnlyList<string> DefaultWhitelist = ["拾取", "采摘", "拾最", "抢取", "招取", "合取"];
    public static readonly IReadOnlyList<string> DefaultBlacklist = ["拾取雪球"];

    private ItemNameRecognitionConfig _itemNameRecognition = new();
    public ItemNameRecognitionConfig ItemNameRecognition
    {
        get => _itemNameRecognition;
        set => _itemNameRecognition = value ?? new();
    }
    public bool Enabled { get; set; } = false;
    public AutoPickTriggerMode TriggerMode { get; set; } = AutoPickTriggerMode.Smart;
    public string OcrEngine { get; set; } = "DirectML";
    public string PickKey { get; set; } = "F";
    public int PressDurationMs { get; set; } = 40;
    public int HoldMaxDurationMs { get; set; } = 700;
    public int HoldNoProgressTimeoutMs { get; set; } = 320;
    public int SmartClusterWindowMs { get; set; } = 2200;
    public int SmartClusterDecayMs { get; set; } = 4000;
    public int CooldownMs { get; set; } = 50;
    public double MinConfidence { get; set; } = 0.50;
    public List<string> Whitelist { get; set; } = [.. DefaultWhitelist];
    public List<string> Blacklist { get; set; } = [.. DefaultBlacklist];
    public bool FastPrescreenEnabled { get; set; } = true;
    public double PrescreenMinScore { get; set; } = 0.70;

    [Newtonsoft.Json.JsonIgnore]
    public List<string> Keywords
    {
        get => Whitelist;
        set => Whitelist = value;
    }
}

public sealed class AutoDialogueConfig
{
    /// <summary>自动对话总开关（默认关闭）。</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>跳过获取新品种结算弹窗（总开关开启后生效）。</summary>
    public bool SkipNewSpeciesPopup { get; set; } = false;
    /// <summary>单次跳过点击之间的最小间隔（毫秒）。</summary>
    public int ClickIntervalMs { get; set; } = 220;
    /// <summary>模拟左键按下保持时长（毫秒）。</summary>
    public int ClickHoldMs { get; set; } = 35;
    /// <summary>单轮连续点击仍未退出弹窗状态时的上限次数。</summary>
    public int MaxConsecutiveClicks { get; set; } = 10;
    /// <summary>达到连点上限后的退避冷却时长（毫秒），避免在非弹窗界面死循环点击。</summary>
    public int FailureBackoffMs { get; set; } = 5000;
}

public enum MusicInputMode
{
    Keyboard = 0,
    Mouse = 1
}

public enum MusicPlaybackMode
{
    PlayOnce = 0,    // 弹完停止（单曲播放完毕自动停止）
    ListLoop = 1,    // 列表循环（顺序播放）
    SingleLoop = 2,  // 单曲循环
    Shuffle = 3      // 随机播放
}

public sealed class MidiImportConfig
{
    /// <summary>跳过 MIDI Channel 10 (索引 9) 打击乐轨。</summary>
    public bool IgnorePercussionChannel { get; set; } = true;
    /// <summary>自动寻找落入自然大调白键比例最高的移调偏移量，映射至 C 大调。</summary>
    public bool AutoTransposeToC { get; set; } = true;
    /// <summary>移调后仍落在黑键上的音符：true 就近吸附到白键，false 忽略。</summary>
    public bool SnapBlackKeysToWhite { get; set; } = true;
    /// <summary>主旋律单音模式（Skyline）：优先保留高音主旋律，过滤伴奏和弦与密集分解音。</summary>
    public bool MelodyOnlyMode { get; set; } = true;
    /// <summary>主旋律模式下，判定为同时和弦的时间窗口（毫秒），窗口内仅保留最高音。</summary>
    public int MelodyChordWindowMs { get; set; } = 80;
    /// <summary>主旋律模式下，相邻两个输出音符的最小时间间隔（毫秒）。</summary>
    public int MinNoteIntervalMs { get; set; } = 110;
    /// <summary>是否将持续时长达到阈值的 MIDI 音符转换为 Hold 长按。</summary>
    public bool EnableHoldNotes { get; set; } = false;
    /// <summary>启用 Hold 时，判定为长按的最小持续毫秒数。</summary>
    public int MinHoldDurationMs { get; set; } = 250;
    /// <summary>Tap 音符默认按键持续毫秒数。</summary>
    public int DefaultTapDurationMs { get; set; } = 45;
}

public sealed class MusicConfig
{
    public MusicPlaybackTimingConfig PlaybackTiming { get; set; } = new();
    public MidiImportConfig MidiImport { get; set; } = new();
    public bool AutomaticPlaybackEnabled { get; set; } = true;
    public int PreparationMs { get; set; } = 3000;
    public string SongsDirectory { get; set; } = string.Empty;
    public string SelectedInstrument { get; set; } = "全部乐器";
    public string SelectedFormat { get; set; } = "全部格式";
    public double PlaybackSpeed { get; set; } = 1.0;
    public MusicInputMode InputMode { get; set; } = MusicInputMode.Keyboard;
    /// <summary>
    /// 仅在代码配置中生效：鼠标输入模式下点击音符后是否恢复光标到原位置。
    /// 默认 false：光标留在游戏窗口内连续点击音符；若为 true 则在点击后瞬移回原位。
    /// </summary>
    public bool RestoreMouseAfterClick { get; set; } = false;
    public bool AutoPauseOnFocusLost { get; set; } = false;
    public bool AutoFocusGameOnPlayback { get; set; } = true;
    public MusicPlaybackMode PlaybackMode { get; set; } = MusicPlaybackMode.PlayOnce;
}

public sealed class HotkeyConfig
{
    public string ToggleMusicTimelineHotkey { get; set; } = "Ctrl+F9";
    public string ToggleMusicOverlayHotkey { get; set; } = "Ctrl+F12";
    public string ToggleAutoPickHotkey { get; set; } = "F8";
    public string ToggleMusicHotkey { get; set; } = "F9";
    public string PreviousSongHotkey { get; set; } = "F10";
    public string NextSongHotkey { get; set; } = "F11";
}
