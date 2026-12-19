namespace BetterPetitPlanet.Core.Config;

public enum InstrumentInputMode
{
    Keyboard,
    Mouse
}

public enum InstrumentPlaybackMode
{
    PlayOnce,
    LoopOne,
    LoopAll,
    Shuffle
}

public sealed record AutoInstrumentConfig
{
    public bool AutomaticPlaybackEnabled { get; init; } = true;
    public bool OverlayEnabled { get; init; } = true;
    public bool GPUOverlayEnabled { get; init; } = true;
    public double PlaybackSpeed { get; init; } = 1;
    public int PreparationMs { get; init; } = 1500;
    public InstrumentPlaybackMode PlaybackMode { get; init; } = InstrumentPlaybackMode.PlayOnce;
    public InstrumentInputMode InputMode { get; init; } = InstrumentInputMode.Keyboard;
    public bool AutoPauseOnFocusLost { get; init; } = true;
    public bool AutoFocusGameOnPlayback { get; init; } = true;
    public string ScoreDirectory { get; init; } = "songs";
    public string SkinDirectory { get; init; } = "instrument-skins";
    public string SkinId { get; init; } = "default";
    public double NoteTravelTimeMs { get; init; } = 1200;
    public int VisualOffsetMs { get; init; }
    public InstrumentOverlayLayoutConfig Layout { get; init; } = new();
    public InstrumentOverlayEffectsConfig Effects { get; init; } = new();
    public MIDIImportOptions MIDIImport { get; init; } = new();

    public AutoInstrumentConfig Sanitize() => this with
    {
        PlaybackSpeed = double.IsFinite(PlaybackSpeed) ? Math.Clamp(PlaybackSpeed, 0.25, 3.0) : 1.0,
        PreparationMs = Math.Clamp(PreparationMs, 0, 8000),
        PlaybackMode = Enum.IsDefined(PlaybackMode) ? PlaybackMode : InstrumentPlaybackMode.PlayOnce,
        InputMode = Enum.IsDefined(InputMode) ? InputMode : InstrumentInputMode.Keyboard,
        ScoreDirectory = string.IsNullOrWhiteSpace(ScoreDirectory) ? "songs" : ScoreDirectory.Trim(),
        SkinDirectory = string.IsNullOrWhiteSpace(SkinDirectory) ? "instrument-skins" : SkinDirectory.Trim(),
        SkinId = string.IsNullOrWhiteSpace(SkinId) ? "default" : SkinId.Trim(),
        NoteTravelTimeMs = double.IsFinite(NoteTravelTimeMs) ? Math.Clamp(NoteTravelTimeMs, 500, 8000) : 1200,
        VisualOffsetMs = Math.Clamp(VisualOffsetMs, -1000, 1000),
        Layout = (Layout ?? new()).Sanitize(),
        Effects = (Effects ?? new()).Sanitize(),
        MIDIImport = MIDIImport ?? new()
    };
}

public sealed record InstrumentOverlayLayoutConfig
{
    public const double DefaultJudgementLine = 1230.0 / 1440.0;

    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; } = 1.0;
    public double Height { get; init; } = 1.0;
    public double Scale { get; init; } = 1.0;
    public double JudgementLine { get; init; } = DefaultJudgementLine;

    public bool IsDefault =>
        Math.Abs(X) < 1e-4 &&
        Math.Abs(Y) < 1e-4 &&
        Math.Abs(Width - 1.0) < 1e-4 &&
        Math.Abs(Height - 1.0) < 1e-4 &&
        Math.Abs(Scale - 1.0) < 1e-4 &&
        Math.Abs(JudgementLine - DefaultJudgementLine) < 1e-3;

    public InstrumentOverlayLayoutConfig Sanitize()
    {
        double width = double.IsFinite(Width) ? Math.Clamp(Width, 0.1, 1.0) : 1.0;
        double height = double.IsFinite(Height) ? Math.Clamp(Height, 0.1, 1.0) : 1.0;
        double x = double.IsFinite(X) ? Math.Clamp(X, 0.0, Math.Max(0.0, 1.0 - width)) : 0.0;
        double y = double.IsFinite(Y) ? Math.Clamp(Y, 0.0, Math.Max(0.0, 1.0 - height)) : 0.0;
        double scale = double.IsFinite(Scale) ? Math.Clamp(Scale, 0.5, 2.0) : 1.0;
        double judgementLine = double.IsFinite(JudgementLine) ? Math.Clamp(JudgementLine, 0.1, 1.0) : DefaultJudgementLine;
        return new()
        {
            X = Math.Round(x, 4),
            Y = Math.Round(y, 4),
            Width = Math.Round(width, 4),
            Height = Math.Round(height, 4),
            Scale = Math.Round(scale, 3),
            JudgementLine = Math.Round(judgementLine, 4)
        };
    }
}

public sealed record InstrumentOverlayEffectsConfig
{
    public bool HitBursts { get; init; } = true;
    public bool HoldGlow { get; init; } = true;
    public bool SyncLines { get; init; } = true;
    public bool LaneGuides { get; init; } = true;
    public bool ShowKeyLabels { get; init; } = true;
    public double Intensity { get; init; } = 1.0;
    public bool ShowBackgroundDeco { get; init; } = true;
    public double BackgroundOpacity { get; init; } = 0.8;

    public InstrumentOverlayEffectsConfig Sanitize() => this with
    {
        Intensity = double.IsFinite(Intensity) ? Math.Clamp(Intensity, 0.1, 1.0) : 1.0,
        BackgroundOpacity = double.IsFinite(BackgroundOpacity) ? Math.Clamp(BackgroundOpacity, 0.0, 1.0) : 0.8
    };
}

public sealed record MIDIImportOptions
{
    public bool IgnorePercussionChannel { get; init; } = true;
    public bool AutoTransposeToC { get; init; } = true;
    public bool SnapBlackKeysToWhite { get; init; } = true;
    public bool MelodyOnlyMode { get; init; } = true;
    public int MelodyChordWindowMs { get; init; } = 80;
    public int MinNoteIntervalMs { get; init; } = 110;
    public bool EnableHoldNotes { get; init; }
    public int MinHoldDurationMs { get; init; } = 250;
    public int DefaultTapDurationMs { get; init; } = 45;
}
