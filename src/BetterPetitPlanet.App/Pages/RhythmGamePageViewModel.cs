using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.RhythmGame;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class RhythmGamePageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, IConfigService config) : ModulePageViewModel(text, lifetime, capture, host, "rhythm-game")
{
    private RhythmSessionSnapshot? _rhythm;
    public override double PreviewHeight => 176;
    public string TurnText => Text.Get($"UI.Rhythm.Turn.{_rhythm?.Turn ?? RhythmTurnState.Unknown}");
    public string AudioText => Text.Get($"UI.Rhythm.Audio.{_rhythm?.AudioMode ??
        (UseProcessLoopback ? RhythmAudioCaptureMode.ProcessLoopback : RhythmAudioCaptureMode.SystemLoopback)}");
    public string RoundText => Text.Get($"UI.Rhythm.Round.{_rhythm?.Engine.Code ?? RhythmStatusCode.WaitingForHost}");
    public string FusionText => Text.Get("UI.Rhythm.Fusion", ("audio", _rhythm?.RecentCues.Length ?? 0),
        ("vision", (_rhythm?.Vision.State.Confidence ?? 0).ToString("P0", Text.Culture)));

    public bool SendGameInput
    {
        get => config.Config.RhythmGame.SendInputEnabled;
        set
        {
            if (value == SendGameInput)
                return;
            TryChange(() => config.Update(current => current with
            {
                RhythmGame = current.RhythmGame with { SendInputEnabled = value }
            }));
            OnPropertyChanged();
        }
    }

    public bool UseProcessLoopback
    {
        get => config.Config.RhythmGame.UseProcessLoopback;
        set
        {
            if (value == UseProcessLoopback)
                return;
            TryChange(() => config.Update(current => current with
            {
                RhythmGame = current.RhythmGame with { UseProcessLoopback = value }
            }));
            OnPropertiesChanged(nameof(UseProcessLoopback), nameof(AudioText));
        }
    }

    public bool FirstBeatRecoveryEnabled
    {
        get => config.Config.RhythmGame.FirstBeatRecoveryEnabled;
        set
        {
            if (value == FirstBeatRecoveryEnabled)
                return;
            TryChange(() => config.Update(current => current with
            {
                RhythmGame = current.RhythmGame with { FirstBeatRecoveryEnabled = value }
            }));
            OnPropertyChanged();
        }
    }

    public int LatencyOffsetMs
    {
        get => config.Config.RhythmGame.LatencyOffsetMs;
        set
        {
            if (value == LatencyOffsetMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                RhythmGame = current.RhythmGame with { LatencyOffsetMs = Math.Clamp(value, -5000, 5000) }
            }));
            OnPropertyChanged();
        }
    }

    protected override void OnTelemetry(AutomationTelemetry? telemetry)
    {
        _rhythm = IsRunning ? telemetry as RhythmSessionSnapshot : null;
        RefreshText();
    }

    protected override (long Seq, long Generation, PreviewFrame Frame)? ReadPreview(long after)
    {
        if (_rhythm?.Vision.Preview is { Image: var frame } preview && frame.FrameSeq > after &&
            frame.Generation == Capture.CurrentGeneration)
        {
            return (frame.FrameSeq, frame.Generation, PreviewFrame.FromCapture(frame,
                [new(preview.HostGestureBounds, PreviewAccent.Primary), new(preview.TurnBannerBounds, PreviewAccent.Secondary)]));
        }
        return base.ReadPreview(after);
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(TurnText), nameof(AudioText), nameof(RoundText), nameof(FusionText));
    }
}
