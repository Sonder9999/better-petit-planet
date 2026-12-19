using System.Globalization;
using System.Windows;
using BetterPetitPlanet.App.Windows;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Config;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class AutoInstrumentPageViewModel
{
    private AutoInstrumentConfig Settings => config.Config.AutoInstrument;

    public string OverlayText => session.OverlayFailure is not null
        ? Text.Get("AutoInstrument.Overlay.DeviceFailed")
        : session.SkinLoadCode is { } code
            ? Text.Get($"AutoInstrument.Skin.{code}")
            : OverlayEnabled
                ? (GPUOverlayEnabled ? Text.Get("UI.Instrument.Overlay.AccelerationReady") : Text.Get("UI.Instrument.Overlay.GPUDisabled"))
                : Text.Get("UI.Instrument.Overlay.Disabled");

    // --- 悬浮谱面与渲染 ---
    public bool OverlayEnabled
    {
        get => Settings.OverlayEnabled;
        set => SetInstrumentConfig(c => c with { OverlayEnabled = value }, nameof(OverlayEnabled), nameof(OverlayText));
    }

    public bool GPUOverlayEnabled
    {
        get => Settings.GPUOverlayEnabled;
        set => SetInstrumentConfig(c => c with { GPUOverlayEnabled = value }, nameof(GPUOverlayEnabled), nameof(OverlayText));
    }

    // --- 播放速度、方式与准备时长 ---
    public double Speed
    {
        get => Settings.PlaybackSpeed;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0.25, 3.0), 2) : 1.0;
            if (Math.Abs(clamped - Settings.PlaybackSpeed) < 1e-4)
                return;
            if (SetInstrumentConfig(c => c with { PlaybackSpeed = clamped }, nameof(Speed)))
                _ = PlaybackEditAsync(() => timeline.SetSpeedAsync(clamped));
        }
    }

    public bool AutomaticPlayback
    {
        get => Settings.AutomaticPlaybackEnabled;
        set => SetInstrumentConfig(c => c with { AutomaticPlaybackEnabled = value }, nameof(AutomaticPlayback));
    }

    public int PreparationMs
    {
        get => Settings.PreparationMs;
        set => SetInstrumentConfig(c => c with { PreparationMs = Math.Clamp(value, 0, 8000) }, nameof(PreparationMs));
    }

    // --- 按键输入与焦点策略 ---
    public bool IsMouseInput
    {
        get => Settings.InputMode == InstrumentInputMode.Mouse;
        set => SetInstrumentConfig(
            c => c with { InputMode = value ? InstrumentInputMode.Mouse : InstrumentInputMode.Keyboard },
            nameof(IsMouseInput), nameof(InputModeDisplayText));
    }

    public string InputModeDisplayText => IsMouseInput ? Text.Get("UI.Instrument.Input.Mouse") : Text.Get("UI.Instrument.Input.Keyboard");

    public bool AutoPauseOnFocusLost
    {
        get => Settings.AutoPauseOnFocusLost;
        set => SetInstrumentConfig(c => c with { AutoPauseOnFocusLost = value }, nameof(AutoPauseOnFocusLost));
    }

    public bool AutoFocusGameOnPlayback
    {
        get => Settings.AutoFocusGameOnPlayback;
        set => SetInstrumentConfig(c => c with { AutoFocusGameOnPlayback = value }, nameof(AutoFocusGameOnPlayback));
    }

    // --- 播放列表模式 ---
    public InstrumentPlaybackMode PlaybackMode => Settings.PlaybackMode;

    public SymbolRegular PlaybackModeSymbol => PlaybackMode switch
    {
        InstrumentPlaybackMode.LoopOne => SymbolRegular.ArrowRepeat124,
        InstrumentPlaybackMode.LoopAll => SymbolRegular.ArrowRepeatAll24,
        InstrumentPlaybackMode.Shuffle => SymbolRegular.ArrowShuffle24,
        _ => SymbolRegular.ArrowRight24
    };

    public string PlaybackModeToolTip => PlaybackMode switch
    {
        InstrumentPlaybackMode.LoopOne => Text.Get("UI.Instrument.Playback.LoopOne"),
        InstrumentPlaybackMode.LoopAll => Text.Get("UI.Instrument.Playback.LoopAll"),
        InstrumentPlaybackMode.Shuffle => Text.Get("UI.Instrument.Playback.Shuffle"),
        _ => Text.Get("UI.Instrument.Playback.Single")
    };

    // --- MIDI 曲谱解析 ---
    public bool MIDIMelodyOnlyMode
    {
        get => Settings.MIDIImport.MelodyOnlyMode;
        set => SetMIDIConfig(m => m with { MelodyOnlyMode = value }, nameof(MIDIMelodyOnlyMode));
    }

    public bool MIDIAutoTransposeToC
    {
        get => Settings.MIDIImport.AutoTransposeToC;
        set => SetMIDIConfig(m => m with { AutoTransposeToC = value }, nameof(MIDIAutoTransposeToC));
    }

    public bool MIDISnapBlackKeysToWhite
    {
        get => Settings.MIDIImport.SnapBlackKeysToWhite;
        set => SetMIDIConfig(m => m with { SnapBlackKeysToWhite = value }, nameof(MIDISnapBlackKeysToWhite));
    }

    public bool MIDIIgnorePercussionChannel
    {
        get => Settings.MIDIImport.IgnorePercussionChannel;
        set => SetMIDIConfig(m => m with { IgnorePercussionChannel = value }, nameof(MIDIIgnorePercussionChannel));
    }

    public bool MIDIEnableHoldNotes
    {
        get => Settings.MIDIImport.EnableHoldNotes;
        set => SetMIDIConfig(m => m with { EnableHoldNotes = value }, nameof(MIDIEnableHoldNotes));
    }

    // --- 谱面流速与视觉偏移 ---
    public double NoteTravelTimeMs
    {
        get => Settings.NoteTravelTimeMs;
        set => SetInstrumentConfig(c => c with { NoteTravelTimeMs = Math.Clamp(value, 500, 8000) }, nameof(NoteTravelTimeMs));
    }

    public int VisualOffsetMs
    {
        get => Settings.VisualOffsetMs;
        set => SetInstrumentConfig(c => c with { VisualOffsetMs = Math.Clamp(value, -1000, 1000) }, nameof(VisualOffsetMs));
    }

    // --- 位置与尺寸 ---
    public double LayoutScale
    {
        get => Settings.Layout.Scale;
        set => SetLayoutConfig(l => l with { Scale = Math.Clamp(value, 0.5, 2.0) }, nameof(LayoutScale));
    }

    public double LayoutX
    {
        get => Settings.Layout.X;
        set => SetLayoutConfig(l => l with { X = Math.Clamp(value, 0.0, Math.Max(0.0, 1.0 - l.Width)) }, nameof(LayoutX));
    }

    public double LayoutY
    {
        get => Settings.Layout.Y;
        set => SetLayoutConfig(l => l with { Y = Math.Clamp(value, 0.0, Math.Max(0.0, 1.0 - l.Height)) }, nameof(LayoutY));
    }

    public double LayoutWidth
    {
        get => Settings.Layout.Width;
        set => SetLayoutConfig(l =>
        {
            double width = Math.Clamp(value, 0.1, 1.0);
            return l with { Width = width, X = Math.Min(l.X, 1.0 - width) };
        }, nameof(LayoutWidth), nameof(LayoutX));
    }

    public double LayoutHeight
    {
        get => Settings.Layout.Height;
        set => SetLayoutConfig(l =>
        {
            double height = Math.Clamp(value, 0.1, 1.0);
            return l with { Height = height, Y = Math.Min(l.Y, 1.0 - height) };
        }, nameof(LayoutHeight), nameof(LayoutY));
    }

    public double JudgementLine
    {
        get => Settings.Layout.JudgementLine;
        set => SetLayoutConfig(l => l with { JudgementLine = Math.Clamp(value, 0.1, 1.0) }, nameof(JudgementLine));
    }

    private bool SetInstrumentConfig(Func<AutoInstrumentConfig, AutoInstrumentConfig> edit, params string[] properties)
    {
        if (!TryChange(() => config.Update(current => current with { AutoInstrument = edit(current.AutoInstrument) })))
            return false;
        OnPropertiesChanged(properties);
        return true;
    }

    private void SetLayoutConfig(Func<InstrumentOverlayLayoutConfig, InstrumentOverlayLayoutConfig> edit, params string[] properties) =>
        SetInstrumentConfig(c => c with { Layout = edit(c.Layout) }, properties);

    private void SetMIDIConfig(Func<MIDIImportOptions, MIDIImportOptions> edit, params string[] properties)
    {
        if (SetInstrumentConfig(c => c with { MIDIImport = edit(c.MIDIImport) }, properties))
            _ = ReloadLibraryCommand.ExecuteAsync(null);
    }

    private void NotifyAllConfigProperties() => OnPropertiesChanged(
        nameof(OverlayEnabled), nameof(GPUOverlayEnabled), nameof(OverlayText),
        nameof(Speed), nameof(AutomaticPlayback), nameof(PreparationMs),
        nameof(IsMouseInput), nameof(InputModeDisplayText), nameof(AutoPauseOnFocusLost), nameof(AutoFocusGameOnPlayback),
        nameof(PlaybackMode), nameof(PlaybackModeSymbol), nameof(PlaybackModeToolTip),
        nameof(MIDIMelodyOnlyMode), nameof(MIDIAutoTransposeToC), nameof(MIDISnapBlackKeysToWhite),
        nameof(MIDIIgnorePercussionChannel), nameof(MIDIEnableHoldNotes),
        nameof(NoteTravelTimeMs), nameof(VisualOffsetMs),
        nameof(LayoutScale), nameof(LayoutX), nameof(LayoutY), nameof(LayoutWidth), nameof(LayoutHeight), nameof(JudgementLine),
        nameof(SongsDirectory), nameof(MusicFolderDisplayText));

    [RelayCommand]
    private void SetPresetSpeed(string? value)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double speed))
            Speed = speed;
    }

    [RelayCommand]
    private void CyclePlaybackMode()
    {
        var next = PlaybackMode switch
        {
            InstrumentPlaybackMode.PlayOnce => InstrumentPlaybackMode.LoopOne,
            InstrumentPlaybackMode.LoopOne => InstrumentPlaybackMode.LoopAll,
            InstrumentPlaybackMode.LoopAll => InstrumentPlaybackMode.Shuffle,
            _ => InstrumentPlaybackMode.PlayOnce
        };
        SetInstrumentConfig(c => c with { PlaybackMode = next },
            nameof(PlaybackMode), nameof(PlaybackModeSymbol), nameof(PlaybackModeToolTip));
    }

    [RelayCommand]
    private void ResetLayout()
    {
        SetInstrumentConfig(c => c with { Layout = new InstrumentOverlayLayoutConfig() },
            nameof(LayoutScale), nameof(LayoutX), nameof(LayoutY), nameof(LayoutWidth), nameof(LayoutHeight), nameof(JudgementLine));
        SetStatus("UI.Instrument.LayoutReset");
    }

    [RelayCommand]
    private void OpenLayoutAdjuster()
    {
        var original = Settings.Layout;
        var adjuster = new InstrumentLayoutAdjustWindow(Text, original, windowMonitor.GetSnapshot(), previewLayout =>
        {
            TryChange(() => config.Update(current => current with
            {
                AutoInstrument = current.AutoInstrument with { Layout = previewLayout }
            }));
            OnPropertiesChanged(nameof(LayoutX), nameof(LayoutY), nameof(LayoutWidth), nameof(LayoutHeight), nameof(JudgementLine));
        });

        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            adjuster.Owner = owner;

        bool? saved = adjuster.ShowDialog();
        if (saved == true)
        {
            SetInstrumentConfig(c => c with { Layout = adjuster.ResultLayout },
                nameof(LayoutScale), nameof(LayoutX), nameof(LayoutY), nameof(LayoutWidth), nameof(LayoutHeight), nameof(JudgementLine));
            SetStatus("UI.Instrument.LayoutSaved");
        }
        else
        {
            SetInstrumentConfig(c => c with { Layout = original },
                nameof(LayoutScale), nameof(LayoutX), nameof(LayoutY), nameof(LayoutWidth), nameof(LayoutHeight), nameof(JudgementLine));
        }
    }
}
