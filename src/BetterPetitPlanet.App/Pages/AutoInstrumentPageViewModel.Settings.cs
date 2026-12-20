using System.Globalization;
using BetterPetitPlanet.Core.Config;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class AutoInstrumentPageViewModel
{
    private AutoInstrumentConfig Settings => config.Config.AutoInstrument;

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
            nameof(IsMouseInput));
    }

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

    private bool SetInstrumentConfig(Func<AutoInstrumentConfig, AutoInstrumentConfig> edit, params string[] properties)
    {
        if (!TryChange(() => config.Update(current => current with { AutoInstrument = edit(current.AutoInstrument) })))
            return false;
        OnPropertiesChanged(properties);
        return true;
    }

    private void NotifyAllConfigProperties() => OnPropertiesChanged(
        nameof(Speed), nameof(AutomaticPlayback), nameof(PreparationMs),
        nameof(IsMouseInput), nameof(AutoPauseOnFocusLost), nameof(AutoFocusGameOnPlayback),
        nameof(PlaybackMode), nameof(PlaybackModeSymbol), nameof(PlaybackModeToolTip),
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
}
