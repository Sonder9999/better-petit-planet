using System.Diagnostics;
using System.Runtime.InteropServices;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.AutoInstrument.Skins;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.AutoInstrument.Playback;

/// <summary>Owns each run's capture reference, detection loop, scheduler and optional overlay.</summary>
public sealed class AutoInstrumentSessionCoordinator : IAsyncDisposable
{
    private readonly AutoInstrumentPlaybackService _playback;
    private readonly AutoInstrumentReadinessCoordinator _readiness;
    private readonly ICaptureHub _capture;
    private readonly IConfigService _config;
    private readonly InstrumentSkinRepository _skins;
    private readonly IAutoInstrumentGPUOverlayBackend? _overlay;
    private readonly IGameWindowMonitor _windows;
    private readonly TimeProvider _clock;
    private readonly AutoInstrumentPlaybackOptions _options;
    private readonly SemaphoreSlim _lifecycle = new(1);
    private SessionRun? _run;
    private bool _disposed;
    private Exception? _overlayFailure;

    public AutoInstrumentSessionCoordinator(AutoInstrumentPlaybackService playback,
        AutoInstrumentReadinessCoordinator readiness, ICaptureHub capture, IConfigService config,
        InstrumentSkinRepository skins, IEnumerable<IAutoInstrumentGPUOverlayBackend> overlays,
        IGameWindowMonitor windows, TimeProvider clock, AutoInstrumentPlaybackOptions options)
    {
        _playback = playback;
        _readiness = readiness;
        _capture = capture;
        _config = config;
        _skins = skins;
        _overlay = overlays.SingleOrDefault();
        _windows = windows;
        _clock = clock;
        _options = options;
    }

    public AutoInstrumentSessionSnapshot Snapshot => _playback.Snapshot;
    public Exception? OverlayFailure => Volatile.Read(ref _overlayFailure) ?? _overlay?.Failure;
    public InstrumentSkinLoadCode? SkinLoadCode { get; private set; }
    public bool HasGPUOverlayBackend => _overlay is not null;

    public bool TryFocusGameWindow()
    {
        var snapshot = _windows.GetSnapshot();
        return snapshot.HasWindow && WindowActivator.TryActivate(snapshot.Handle);
    }

    internal async Task<AutoInstrumentStatusCode> StartAsync(PerformanceTimeline score, double? startPositionMs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(score);
        if (startPositionMs is { } position && !double.IsFinite(position))
            throw new ArgumentOutOfRangeException(nameof(startPositionMs));

        var chart = new InstrumentChartIndex(score);
        SessionRun run;
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopRunAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var settings = _config.Config.AutoInstrument.Sanitize();
            if (settings.AutoFocusGameOnPlayback)
                TryFocusGameWindow();
            _playback.Load(chart, settings, startPositionMs);
            _playback.RequestStart();
            Volatile.Write(ref _overlayFailure, null);
            SkinLoadCode = null;
            if (_playback.IsTerminal)
                return _playback.Snapshot.Status;

            run = new SessionRun(cancellationToken);
            _run = run;
            run.Worker = Task.Run(() => RunAsync(run, chart, settings));
        }
        finally
        {
            _lifecycle.Release();
        }

        return await run.Started.Task.ConfigureAwait(false);
    }

    internal Task PauseAsync() => EditAsync(playback => playback.Pause());

    internal Task ResumeAsync() => EditAsync(playback =>
    {
        if (_config.Config.AutoInstrument.AutoFocusGameOnPlayback)
            TryFocusGameWindow();
        playback.RequestStart();
    });

    internal Task SeekAsync(double positionMs, bool resume) => EditAsync(playback =>
    {
        playback.Seek(positionMs);
        if (resume)
        {
            if (_config.Config.AutoInstrument.AutoFocusGameOnPlayback)
                TryFocusGameWindow();
            playback.RequestStart();
        }
    });

    internal Task SetSpeedAsync(double speed) => EditAsync(playback => playback.SetSpeed(speed));

    private async Task EditAsync(Action<AutoInstrumentPlaybackService> edit)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            edit(_playback);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopRunAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopRunAsync()
    {
        _playback.Stop();
        if (_run is not { } run)
            return;

        _run = null;
        try
        {
            run.Cancellation.Cancel();
            await run.Worker.ConfigureAwait(false);
        }
        finally
        {
            run.Cancellation.Dispose();
        }
    }

    private async Task RunAsync(SessionRun run, InstrumentChartIndex chart, AutoInstrumentConfig settings)
    {
        var token = run.Cancellation.Token;
        using var cancelPlayback = token.Register(() => _playback.Stop(AutoInstrumentStatusCode.Cancelled));
        using var probeLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? probe = null;
        bool acquired = false;
        try
        {
            token.ThrowIfCancellationRequested();
            _capture.AcquireSession(AutoInstrumentPlaybackService.OwnerId);
            acquired = true;
            _readiness.Reset();
            probe = Task.Run(() => ProbeAsync(probeLifetime.Token));

            await ScheduleAsync(run, chart, settings, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _playback.Stop(AutoInstrumentStatusCode.Cancelled);
        }
        catch (Exception error)
        {
            _playback.Stop(AutoInstrumentStatusCode.Faulted);
            Trace.TraceError("AutoInstrument.SessionFaulted ErrorType={0} HResult={1:x8}", error.GetType().Name, error.HResult);
        }
        finally
        {
            _playback.Stop();
            probeLifetime.Cancel();
            StopOverlay();
            try
            {
                if (probe is not null)
                    await probe.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Trace.TraceError("AutoInstrument.CleanupFailed ErrorType={0} HResult={1:x8}", error.GetType().Name, error.HResult);
            }
            finally
            {
                if (acquired)
                    await ReleaseCaptureAsync().ConfigureAwait(false);
                run.Started.TrySetResult(_playback.Snapshot.Status);
            }
        }
    }

    private async Task ReleaseCaptureAsync()
    {
        try { await _capture.ReleaseSessionAsync(AutoInstrumentPlaybackService.OwnerId).ConfigureAwait(false); }
        catch (Exception error)
        {
            Trace.TraceError("AutoInstrument.CaptureReleaseFailed ErrorType={0} HResult={1:x8}", error.GetType().Name, error.HResult);
        }
    }

    private async Task ProbeAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(_options.ProbeInterval, _clock);
            do
            {
                token.ThrowIfCancellationRequested();
                _readiness.Probe();
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _playback.Stop(AutoInstrumentStatusCode.Faulted);
            Trace.TraceError("AutoInstrument.ProbeFaulted ErrorType={0} HResult={1:x8}", error.GetType().Name, error.HResult);
        }
    }

    private async Task ScheduleAsync(SessionRun run, InstrumentChartIndex chart, AutoInstrumentConfig initialSettings,
        CancellationToken token)
    {
        bool playing = false;
        long? lastPublish = null;
        AutoInstrumentSessionSnapshot? previous = null;
        InstrumentRenderStyle? previousStyle = null;
        ulong previousManual = 0;
        var hits = new List<InstrumentHitEvent>();

        AutoInstrumentConfig currentSettings = initialSettings;
        var style = InstrumentRenderStyle.FromConfig(currentSettings, _config.Config.GameKeys);
        string loadedSkinId = "";
        InstrumentSkin skin = InstrumentSkin.Default;
        IAutoInstrumentGPUOverlayBackend? activeOverlay = null;
        bool overlayFaulted = false;

        void SyncConfig()
        {
            var latestAppConfig = _config.Config;
            var latest = latestAppConfig.AutoInstrument.Sanitize();
            if (latest != currentSettings)
            {
                currentSettings = latest;
                _playback.UpdateRuntimeOptions(latest);
            }

            style = InstrumentRenderStyle.FromConfig(currentSettings, latestAppConfig.GameKeys);
            bool wantOverlay = currentSettings.OverlayEnabled && currentSettings.GPUOverlayEnabled && !overlayFaulted;
            if (!wantOverlay)
            {
                if (activeOverlay is not null)
                {
                    StopOverlay();
                    activeOverlay = null;
                }
                return;
            }

            activeOverlay = _overlay;
            if (activeOverlay is not null && !string.Equals(loadedSkinId, currentSettings.SkinId, StringComparison.OrdinalIgnoreCase))
            {
                var result = _skins.Load(currentSettings.SkinId, token);
                SkinLoadCode = result.Code;
                skin = result.Skin;
                loadedSkinId = currentSettings.SkinId;
            }
        }

        SyncConfig();

        using var timer = new PeriodicTimer(_options.SchedulerInterval, _clock);
        do
        {
            token.ThrowIfCancellationRequested();
            SyncConfig();

            var readiness = _readiness.Check(chart.Timeline.Metadata.Instrument);
            hits.Clear();
            var snapshot = _playback.Advance(readiness, hits);
            if (snapshot.Phase is AutoInstrumentPlaybackPhase.Stopped or AutoInstrumentPlaybackPhase.Completed)
                return;

            if (snapshot.Phase != AutoInstrumentPlaybackPhase.Preparing)
                run.Started.TrySetResult(snapshot.Status);
            if (playing != (snapshot.Phase == AutoInstrumentPlaybackPhase.Playing))
            {
                playing = !playing;
                _readiness.SetPlaying(playing);
            }

            ulong manual = readiness.IsReady ? readiness.ManualLanes : 0;
            bool styleChanged = !Equals(previousStyle, style);
            if (activeOverlay is not null && (hits.Count != 0 || previousManual != manual || styleChanged ||
                previous?.ActiveLanes != snapshot.ActiveLanes || previous?.Revision != snapshot.Revision ||
                lastPublish is null || _clock.GetElapsedTime(lastPublish.Value, snapshot.Timestamp) >= _options.SnapshotInterval))
            {
                try
                {
                    var windowForOverlay = readiness.IsReady || (!currentSettings.AutoPauseOnFocusLost && !currentSettings.AutomaticPlaybackEnabled && readiness.Window.CanCapture)
                        ? readiness.Window
                        : default;
                    activeOverlay.Publish(new(snapshot, windowForOverlay, chart, style, manual), skin,
                        CollectionsMarshal.AsSpan(hits));
                    if (activeOverlay.Failure is { } failure)
                        throw new InvalidOperationException("AutoInstrument.Overlay.DeviceFailed", failure);
                }
                catch (Exception error)
                {
                    Volatile.Write(ref _overlayFailure, error);
                    StopOverlay();
                    activeOverlay = null;
                    overlayFaulted = true;
                }
                lastPublish = snapshot.Timestamp;
                previous = snapshot;
                previousStyle = style;
                previousManual = manual;
            }
        }
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    private void StopOverlay()
    {
        try { _overlay?.Stop(); }
        catch (Exception error)
        {
            Volatile.Write(ref _overlayFailure, error);
            Trace.TraceError("AutoInstrument.OverlayStopFailed ErrorType={0} HResult={1:x8}", error.GetType().Name, error.HResult);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            await StopRunAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private sealed class SessionRun(CancellationToken token)
    {
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
        public TaskCompletionSource<AutoInstrumentStatusCode> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Worker { get; set; } = Task.CompletedTask;
    }
}
