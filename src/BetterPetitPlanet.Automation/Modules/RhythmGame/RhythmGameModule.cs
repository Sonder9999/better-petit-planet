using System.Runtime.ExceptionServices;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

public sealed class RhythmGameModule : IAutomationModule
{
    private const int AudioStallMs = 2_000;
    private readonly AppPathResolver _paths;
    private readonly IConfigService _config;
    private readonly VisionOverrides _overrides;
    private readonly TimeProvider _clock;
    private readonly Func<RhythmGameConfig, uint, CancellationToken, Task<IRhythmAudioSource>> _createAudio;
    private readonly PriorityQueue<RhythmPlannedKey, double> _due = new();
    private Session? _session;
    private RhythmVisionFrame? _inputEvidence;
    private RhythmPlannedKey? _sent;

    public RhythmGameModule(AppPathResolver paths, IConfigService config, VisionOverrides overrides, TimeProvider clock)
        : this(paths, config, overrides, clock, (settings, pid, stop) => CreateAudioAsync(paths, settings, pid, stop)) { }

    internal RhythmGameModule(AppPathResolver paths, IConfigService config, VisionOverrides overrides, TimeProvider clock,
        Func<RhythmGameConfig, uint, CancellationToken, Task<IRhythmAudioSource>> createAudio)
    {
        _paths = paths;
        _config = config;
        _overrides = overrides;
        _clock = clock;
        _createAudio = createAudio;
    }

    public string ModuleId => "rhythm-game";
    public string LocalizationKey => "Module.RhythmGame";
    public AutomationCapabilities RequiredCapabilities => AutomationCapabilities.Capture |
        AutomationCapabilities.Perception | AutomationCapabilities.Input;
    public bool SupportsStaminaGuard => false;
    public int DefaultCadenceMs => 16;
    public InputPriority InputPriority => InputPriority.CriticalAction;
    public bool ReceivesInterruptions => true;
    public bool RequiresCurrentCommandFrame => true;

    public GuardStopReason? CheckInputScene(PerceptionSnapshot snapshot) =>
        snapshot.Scene is { IsValid: true, Value: { IsMapOpen: false, State: not SceneState.ToolWheelOpen } }
            ? GuardStopReason.None : GuardStopReason.SceneBlocked;

    public GuardStopReason CheckCommand(AutomationCommand command, PerceptionSnapshot latest) =>
        _config.Config.RhythmGame.SendInputEnabled && latest.Status == PerceptionFrameStatus.Valid &&
        RhythmVisionAnalyzer.ConfirmsReplay(Volatile.Read(ref _inputEvidence), latest.Frame)
            ? GuardStopReason.None : GuardStopReason.InvalidEvidence;

    public async ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context)
    {
        Volatile.Write(ref _inputEvidence, null);
        var config = _config.Config;
        var settings = config.RhythmGame;
        if (_session is { } old && old.ProcessId != context.Window.ProcessId)
            await DisposeSessionAsync().ConfigureAwait(false);

        var frame = context.Frame;
        bool mayRead = frame is not null && context.Perception is { Status: PerceptionFrameStatus.Valid } observed &&
            observed.Frame == frame.Info && context.Window.AcceptsInput && context.Window.ProcessId == frame.Info.ProcessId &&
            context.Interruption == GuardStopReason.None && CheckInputScene(observed) == GuardStopReason.None;

        if (!mayRead)
        {
            _due.Clear();
            _sent = null;
            if (_session is not { } inactive)
                return default;
            inactive.ThrowIfFailed();
            double seconds = inactive.Audio.Clock.Seconds;
            inactive.Fusion.Invalidate(seconds);
            return Release(inactive.Fusion.BuildSnapshot(seconds, context.Window.AcceptsInput, settings.SendInputEnabled, inactive.Audio.ActiveMode));
        }

        if (_session is null)
        {
            var audio = await _createAudio(settings, context.Window.ProcessId, context.StopToken).ConfigureAwait(false);
            try
            {
                var session = new Session(context.Window.ProcessId, audio, new RhythmFusionCoordinator(new RhythmOptions
                {
                    CompensationSeconds = Math.Clamp(settings.LatencyOffsetMs, -2_000, 2_000) / 1_000d
                }, settings.FirstBeatRecoveryEnabled));
                _session = session;
                session.Vision = new RhythmVisionAnalyzer(_paths, config.GetActiveClientProfile().ClientLocale ?? "common");
                await audio.StartAsync(context.StopToken).ConfigureAwait(false);
            }
            catch
            {
                if (_session is null)
                    await audio.DisposeAsync().ConfigureAwait(false);
                else
                    await DisposeSessionAsync().ConfigureAwait(false);
                throw;
            }
            // The frame borrowed by the startup tick may have expired during WASAPI initialization.
            return default;
        }

        var active = _session;
        active.ThrowIfFailed();
        if (_sent is { } sent && context.InputReceipt is { } receipt)
        {
            if (receipt.Accepted)
                active.Fusion.ConfirmDispatched();
            else if (receipt.Reason == GuardStopReason.InvalidEvidence)
                _due.Enqueue(sent, sent.DueSeconds);
        }
        _sent = null;

        double now = active.Audio.Clock.Seconds;
        active.Fusion.FirstBeatRecoveryEnabled = settings.FirstBeatRecoveryEnabled;
        double frameAge = Math.Max(0, _clock.GetElapsedTime(frame!.Info.CapturedTimestamp, _clock.GetTimestamp()).TotalSeconds);
        double frameSeconds = Math.Max(0, now - frameAge);
        var thresholds = _overrides.Current;
        var vision = active.Vision!.Read(frame, frameSeconds, SceneThreshold(settings), thresholds);
        bool reset = active.Fusion.OnVisionFrame(vision, frameSeconds, thresholds);
        bool audioFresh = active.Audio.Clock.IsFresh(AudioStallMs);
        var tick = active.Fusion.Tick(now, isTargetForeground: true, audioFresh, canReplay: settings.SendInputEnabled);
        var snapshot = active.Fusion.BuildSnapshot(now, true, settings.SendInputEnabled, active.Audio.ActiveMode);
        if (reset || tick.ShouldCancelPresses || active.TakeCancellation() || !settings.SendInputEnabled ||
            !audioFresh || !RhythmVisionAnalyzer.ConfirmsReplay(vision, frame.Info))
        {
            _due.Clear();
            return Release(snapshot);
        }

        foreach (var key in tick.DueKeys)
            _due.Enqueue(key, key.DueSeconds);
        while (_due.TryPeek(out var expired, out _) && now - expired.DueSeconds > .09)
            _due.Dequeue();

        if (!_due.TryDequeue(out var next, out _))
            return new(IncompatibleWithGuards: true) { Telemetry = snapshot };
        context.StopToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _inputEvidence, vision);
        _sent = next;
        return new(new(AutomationCommandKind.HoldAction, ToAction(next.Kind))
        {
            ActionHoldMs = Math.Clamp(settings.HoldMilliseconds, 10, 100)
        }, IncompatibleWithGuards: true)
        {
            Telemetry = snapshot,
            InputBaselineTimestamp = frame.Info.CapturedTimestamp
        };
    }

    public ValueTask OnRunEndedAsync(AutomationRunId run) => DisposeSessionAsync();

    private static AutomationTickResult Release(RhythmSessionSnapshot snapshot) =>
        new(new(AutomationCommandKind.ReleaseLease, StartsNewWork: false),
            IncompatibleWithGuards: snapshot.Vision.State.IsGameScene) { Telemetry = snapshot };

    private async ValueTask DisposeSessionAsync()
    {
        var active = _session;
        _session = null;
        _due.Clear();
        _sent = null;
        Volatile.Write(ref _inputEvidence, null);
        if (active is not null)
            await active.DisposeAsync().ConfigureAwait(false);
    }

    private static GameAction ToAction(RhythmCueKind note) => note switch
    {
        RhythmCueKind.W => GameAction.RhythmUp,
        RhythmCueKind.A => GameAction.RhythmLeft,
        RhythmCueKind.D => GameAction.RhythmRight,
        _ => throw new ArgumentOutOfRangeException(nameof(note))
    };

    private static double SceneThreshold(RhythmGameConfig settings) =>
        double.IsFinite(settings.SceneThreshold) ? Math.Clamp(settings.SceneThreshold, .1, 1) : .80;

    private static async Task<IRhythmAudioSource> CreateAudioAsync(AppPathResolver paths, RhythmGameConfig settings,
        uint processId, CancellationToken stop)
    {
        var detector = await RhythmTemplateDetector.LoadAsync(paths.AssetPath("RhythmGame/audio/profile.json"), stop).ConfigureAwait(false);
        return new ProcessLoopbackAudioCapture(detector,
            settings.UseProcessLoopback ? RhythmAudioCaptureMode.ProcessLoopback : RhythmAudioCaptureMode.SystemLoopback,
            checked((int)processId));
    }

    private sealed class Session : IAsyncDisposable
    {
        private Exception? _failure;
        private int _cancelPresses;

        public Session(uint processId, IRhythmAudioSource audio, RhythmFusionCoordinator fusion)
        {
            ProcessId = processId;
            Audio = audio;
            Fusion = fusion;
            audio.CueDetected += OnCue;
            audio.Failed += OnFailure;
        }

        public uint ProcessId { get; }
        public IRhythmAudioSource Audio { get; }
        public RhythmFusionCoordinator Fusion { get; }
        public RhythmVisionAnalyzer? Vision { get; set; }

        public bool TakeCancellation() => Interlocked.Exchange(ref _cancelPresses, 0) != 0;

        public void ThrowIfFailed()
        {
            if (Volatile.Read(ref _failure) is { } failure)
                ExceptionDispatchInfo.Throw(failure);
        }

        private void OnCue(RhythmAudioCue cue)
        {
            if (Fusion.OnAudioCue(cue, Audio.Clock.Seconds))
                Interlocked.Exchange(ref _cancelPresses, 1);
        }

        private void OnFailure(Exception error) => Volatile.Write(ref _failure, error);

        public async ValueTask DisposeAsync()
        {
            Audio.CueDetected -= OnCue;
            Audio.Failed -= OnFailure;
            try { await Audio.DisposeAsync().ConfigureAwait(false); }
            finally { Vision?.Dispose(); }
        }
    }
}
