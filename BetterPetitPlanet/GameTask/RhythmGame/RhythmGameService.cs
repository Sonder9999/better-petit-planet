using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.RhythmGame;

/// <summary>
/// Orchestrates live dual-channel (process-level WASAPI audio + OpenCV vision) rhythm game recognition
/// and optional SendInput playback inside BetterPetitPlanet.
/// </summary>
public sealed class RhythmGameService : IRhythmGameService
{
    private static readonly RhythmRoi DefaultSceneRoi = new(0.35, 0.81, 0.31, 0.13);
    private const int SchedulerIntervalMs = 4;
    private const int VisionIntervalMs = 33;
    private const int AudioStallMs = 2000;
    private const int MaxUiLogEntries = 40;

    private readonly IConfigService _configService;
    private readonly GameProcessDetector _processDetector;
    private readonly ILogger<RhythmGameService> _logger;
    private readonly RhythmHardwareKeyOutput _keyOutput;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _logLock = new();
    private readonly Queue<string> _recentLogs = [];

    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _roundCts;
    private ProcessLoopbackAudioCapture? _audioSource;
    private RhythmVisionAnalyzer? _visionAnalyzer;
    private RhythmFusionCoordinator? _coordinator;
    private Task? _schedulerTask;
    private Task? _visionTask;
    private readonly List<Task> _activePresses = [];
    private readonly object _pressLock = new();
    private Task _completion = Task.CompletedTask;
    private int _closing;

    private volatile bool _isRunning;
    private volatile bool _sendInputEnabled;
    private volatile bool _useProcessLoopback;
    private volatile bool _firstBeatRecoveryEnabled;
    private int _latencyOffsetMs;
    private string _statusText = "就绪 · 点击「开始监听」启动音游双通道识别";
    private RhythmSessionSnapshot _snapshot;

    public BetaModuleDescriptor Descriptor { get; } = new(
        "rhythm-game",
        "音游助手",
        "Beta · 玩法与地图",
        "音频+视觉双通道",
        "BetterPetitPlanet.GameTask.RhythmGame",
        true);

    public bool IsRunning => _isRunning;
    public string StatusText => _statusText;
    public Task Completion => Volatile.Read(ref _completion);
    public string LogDirectoryPath { get; }
    public RhythmSessionSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);

    public event EventHandler? StateChanged;

    public RhythmGameService(
        IConfigService configService,
        GameProcessDetector processDetector,
        ILogger<RhythmGameService> logger)
    {
        _configService = configService;
        _processDetector = processDetector;
        _logger = logger;
        _keyOutput = new RhythmHardwareKeyOutput(processDetector, logger);
        LogDirectoryPath = Path.Combine(AppPathResolver.InstallRoot, "data", "logs");

        var cfg = _configService.Config.RhythmGame;
        _sendInputEnabled = cfg.SendInputEnabled;
        _useProcessLoopback = cfg.UseProcessLoopback;
        _firstBeatRecoveryEnabled = cfg.FirstBeatRecoveryEnabled;
        _latencyOffsetMs = Math.Clamp(cfg.LatencyOffsetMs, -500, 500);

        _snapshot = CreateIdleSnapshot();
    }

    public bool SendInputEnabled
    {
        get => _sendInputEnabled;
        set
        {
            if (_sendInputEnabled == value) return;
            _sendInputEnabled = value;
            _configService.Config.RhythmGame.SendInputEnabled = value;
            _configService.Save();

            if (_coordinator is { } coord && _audioSource is { } audio)
            {
                CancelRoundPresses();
                coord.ResetRound("运行模式已切换，等待新的 T", audio.Clock.Seconds);
            }

            RecordLog("Info", "mode.changed", $"sendInput={value}");
            NotifyStateChanged();
        }
    }

    public bool UseProcessLoopback
    {
        get => _useProcessLoopback;
        set
        {
            if (_useProcessLoopback == value) return;
            _useProcessLoopback = value;
            _configService.Config.RhythmGame.UseProcessLoopback = value;
            _configService.Save();
            RecordLog("Info", "audio.mode.configured", $"useProcessLoopback={value} (下次启动监听生效)");
            NotifyStateChanged();
        }
    }

    public bool FirstBeatRecoveryEnabled
    {
        get => _firstBeatRecoveryEnabled;
        set
        {
            if (_firstBeatRecoveryEnabled == value) return;
            _firstBeatRecoveryEnabled = value;
            _configService.Config.RhythmGame.FirstBeatRecoveryEnabled = value;
            _configService.Save();
            if (_coordinator is { } coord) coord.FirstBeatRecoveryEnabled = value;
            RecordLog("Info", "first_beat_recovery.changed", $"enabled={value}");
            NotifyStateChanged();
        }
    }

    public int LatencyOffsetMs
    {
        get => _latencyOffsetMs;
        set
        {
            int clamped = Math.Clamp(value, -500, 500);
            if (_latencyOffsetMs == clamped) return;
            _latencyOffsetMs = clamped;
            _configService.Config.RhythmGame.LatencyOffsetMs = clamped;
            _configService.Save();
            RecordLog("Info", "latency.changed", $"offsetMs={clamped} (下次启动监听生效)");
            NotifyStateChanged();
        }
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法启动监听。";

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning) return _statusText;

            string baseAssets = Path.Combine(AppContext.BaseDirectory, "Assets", "RhythmGame");
            string profilePath = Path.Combine(baseAssets, "audio", "profile.json");
            string visionDir = Path.Combine(baseAssets, "vision");

            if (!File.Exists(profilePath))
            {
                _statusText = $"缺少音频模板配置: {profilePath}";
                RecordLog("Error", "session.start_failed", _statusText);
                NotifyStateChanged();
                return _statusText;
            }

            if (!Directory.Exists(visionDir))
            {
                _statusText = $"缺少视觉模板目录: {visionDir}";
                RecordLog("Error", "session.start_failed", _statusText);
                NotifyStateChanged();
                return _statusText;
            }

            // Discover game process for process-level WASAPI loopback
            int targetPid = 0;
            using (var proc = _processDetector.FindProcess())
            {
                if (proc is not null) targetPid = proc.Id;
            }

            var requestedMode = _useProcessLoopback
                ? RhythmAudioCaptureMode.ProcessLoopback
                : RhythmAudioCaptureMode.SystemLoopback;

            if (requestedMode == RhythmAudioCaptureMode.ProcessLoopback && targetPid <= 0)
            {
                _statusText = "未检测到游戏进程，无法开启进程级音频采集；请先启动游戏，或关闭「进程级音频隔离」改用系统回环。";
                RecordLog("Warn", "session.waiting_game", "targetPid=0 requestedMode=ProcessLoopback");
                NotifyStateChanged();
                return _statusText;
            }

            var detector = await RhythmTemplateDetector.LoadAsync(profilePath, cancellationToken).ConfigureAwait(false);
            var cfg = _configService.Config.RhythmGame;
            var options = new RhythmOptions
            {
                MinimumConfidence = 0.54,
                CooldownSeconds = 0.12,
                CompensationSeconds = _latencyOffsetMs / 1000.0,
                MaximumRoundSeconds = 60,
                LateToleranceSeconds = 0.09
            };

            var visionAnalyzer = new RhythmVisionAnalyzer(visionDir, DefaultSceneRoi, cfg.SceneThreshold);
            var coordinator = new RhythmFusionCoordinator(options, _firstBeatRecoveryEnabled, RecordLog);
            var audioSource = new ProcessLoopbackAudioCapture(
                detector,
                detector.SampleRate,
                requestedMode,
                targetPid,
                (lvl, msg) => RecordLog(lvl, "audio.capture", msg));

            try
            {
                audioSource.CueDetected += OnAudioCue;
                audioSource.Failed += OnAudioFailed;
                audioSource.Start();
            }
            catch
            {
                await audioSource.DisposeAsync().ConfigureAwait(false);
                visionAnalyzer.Dispose();
                throw;
            }

            _visionAnalyzer = visionAnalyzer;
            _coordinator = coordinator;
            _audioSource = audioSource;
            _sessionCts = new CancellationTokenSource();
            _roundCts = new CancellationTokenSource();
            _isRunning = true;

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _completion, tcs.Task);

            var token = _sessionCts.Token;
            _schedulerTask = Task.Run(() => SchedulerLoopAsync(token, tcs), CancellationToken.None);
            _visionTask = Task.Run(() => VisionLoopAsync(token), CancellationToken.None);

            string modeLabel = audioSource.ActiveMode == RhythmAudioCaptureMode.ProcessLoopback
                ? $"进程级音频 (PID {audioSource.BoundProcessId})"
                : "系统全局回环";
            _statusText = $"监听中 · {modeLabel} · {(_sendInputEnabled ? "按键模式" : "观察模式")}";

            RecordLog("Info", "session.started",
                $"mode={audioSource.ActiveMode} pid={audioSource.BoundProcessId} format=\"{audioSource.FormatDescription}\" sendInput={_sendInputEnabled} latencyMs={_latencyOffsetMs} firstBeatRecovery={_firstBeatRecoveryEnabled} hasBanners={visionAnalyzer.HasTurnBanners} hasPoses={visionAnalyzer.HasPoseTemplates}");

            PublishSnapshot();
            return _statusText;
        }
        catch (Exception ex)
        {
            _statusText = $"启动失败: {ex.Message}";
            RecordLog("Error", "session.start_exception", ex.ToString());
            NotifyStateChanged();
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopInternalAsync("用户停止监听").ConfigureAwait(false);
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void RequestStop(long deadlineMs)
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        _isRunning = false;
        _keyOutput.ReleaseAll();
        try { _roundCts?.Cancel(); } catch { }
        try { _sessionCts?.Cancel(); } catch { }
        _ = Task.Run(async () =>
        {
            try
            {
                if (_audioSource is { } audio) await audio.DisposeAsync().ConfigureAwait(false);
            }
            catch { }
        });
    }

    private async Task StopInternalAsync(string reason)
    {
        if (!_isRunning && _audioSource is null && _visionAnalyzer is null)
        {
            _statusText = "已停止";
            PublishSnapshot();
            return;
        }

        _isRunning = false;
        CancelRoundPresses();
        try { _sessionCts?.Cancel(); } catch { }

        if (_audioSource is { } audio)
        {
            audio.CueDetected -= OnAudioCue;
            audio.Failed -= OnAudioFailed;
            await audio.DisposeAsync().ConfigureAwait(false);
            _audioSource = null;
        }

        var bgTasks = new[] { _schedulerTask, _visionTask }.OfType<Task>().ToArray();
        if (bgTasks.Length > 0)
        {
            try { await Task.WhenAll(bgTasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }
        _schedulerTask = null;
        _visionTask = null;

        Task[] presses;
        lock (_pressLock) { presses = _activePresses.ToArray(); _activePresses.Clear(); }
        if (presses.Length > 0)
        {
            try { await Task.WhenAll(presses).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch { }
        }

        _keyOutput.ReleaseAll();
        _visionAnalyzer?.Dispose();
        _visionAnalyzer = null;
        _coordinator = null;

        _roundCts?.Dispose();
        _roundCts = null;
        _sessionCts?.Dispose();
        _sessionCts = null;

        _statusText = $"已停止 ({reason})";
        RecordLog("Info", "session.stopped", $"reason=\"{reason}\"");
        PublishSnapshot();
    }

    private void OnAudioCue(RhythmAudioCue cue)
    {
        var coord = _coordinator;
        var audio = _audioSource;
        if (!_isRunning || coord is null || audio is null) return;

        bool cancelPresses = coord.OnAudioCue(cue, audio.Clock.Seconds);
        if (cancelPresses) CancelRoundPresses();
    }

    private void OnAudioFailed(Exception ex)
    {
        if (!_isRunning) return;
        RecordLog("Error", "audio.failed", ex.Message);
        _ = Task.Run(async () =>
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try { await StopInternalAsync($"音频异常: {ex.Message}").ConfigureAwait(false); }
            finally { _lifecycleLock.Release(); }
        });
    }

    private async Task SchedulerLoopAsync(CancellationToken ct, TaskCompletionSource completionTcs)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(SchedulerIntervalMs));
            var nextUi = DateTime.UtcNow;

            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var coord = _coordinator;
                var audio = _audioSource;
                if (coord is null || audio is null) break;

                double now = audio.Clock.Seconds;
                bool fg = _keyOutput.IsTargetForeground;
                bool fresh = audio.Clock.IsFresh(AudioStallMs);

                var tick = coord.Tick(now, fg, fresh);
                if (tick.ShouldCancelPresses) CancelRoundPresses();

                foreach (var key in tick.DueKeys)
                {
                    double deltaMs = (now - key.DueSeconds) * 1000.0;
                    if (_sendInputEnabled)
                    {
                        RecordLog("Info", "key.sent",
                            $"key={key.Kind} due={key.DueSeconds:F3}s now={now:F3}s delta={deltaMs:+0.0;-0.0}ms offset=+{key.OffsetSeconds:F3}s");
                        DispatchKeyPress(key);
                    }
                    else
                    {
                        RecordLog("Info", "key.observed",
                            $"key={key.Kind} due={key.DueSeconds:F3}s now={now:F3}s delta={deltaMs:+0.0;-0.0}ms offset=+{key.OffsetSeconds:F3}s");
                    }
                }

                lock (_pressLock) _activePresses.RemoveAll(t => t.IsCompleted);

                if (DateTime.UtcNow >= nextUi)
                {
                    PublishSnapshot();
                    nextUi = DateTime.UtcNow.AddMilliseconds(100);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordLog("Error", "scheduler.failed", ex.ToString());
        }
        finally
        {
            _keyOutput.ReleaseAll();
            completionTcs.TrySetResult();
        }
    }

    private async Task VisionLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(VisionIntervalMs));
            int frameCounter = 0;

            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var analyzer = _visionAnalyzer;
                var coord = _coordinator;
                var audio = _audioSource;
                if (analyzer is null || coord is null || audio is null) break;

                var hwnd = _processDetector.FindMainWindowHandleCached();
                double now = audio.Clock.Seconds;

                RhythmVisionFrame frame;
                if (hwnd == IntPtr.Zero || !_processDetector.IsGameForegroundCached())
                {
                    frame = new RhythmVisionFrame(new RhythmVisionState(false, "目标窗口不在前台", 0), null);
                }
                else
                {
                    // Encode preview PNG at ~3 Hz (every 10th tick) to avoid unnecessary PNG encoding overhead
                    bool encodePreview = (frameCounter++ % 10) == 0;
                    frame = analyzer.CaptureFromWindow(hwnd, now, encodePreview);
                }

                bool cancelPresses = coord.OnVisionFrame(frame, now);
                if (cancelPresses) CancelRoundPresses();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordLog("Error", "vision.failed", ex.ToString());
        }
    }

    private void DispatchKeyPress(RhythmPlannedKey key)
    {
        var roundToken = _roundCts?.Token ?? CancellationToken.None;
        int holdMs = _configService.Config.RhythmGame.HoldMilliseconds;
        var task = Task.Run(async () =>
        {
            try
            {
                await _keyOutput.PressAsync(key.Kind, holdMs, roundToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (roundToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                RecordLog("Error", "key.press_failed", $"key={key.Kind} err={ex.Message}");
            }
        }, CancellationToken.None);

        lock (_pressLock) _activePresses.Add(task);
    }

    private void CancelRoundPresses()
    {
        var prev = Interlocked.Exchange(ref _roundCts, new CancellationTokenSource());
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
        _keyOutput.ReleaseAll();
    }

    private void PublishSnapshot()
    {
        IReadOnlyList<string> logs;
        lock (_logLock) logs = _recentLogs.Reverse().ToArray();

        if (_coordinator is { } coord && _audioSource is { } audio)
        {
            Volatile.Write(ref _snapshot, coord.BuildSnapshot(
                isRunning: _isRunning,
                clockSeconds: audio.Clock.Seconds,
                isTargetForeground: _keyOutput.IsTargetForeground,
                sendInputEnabled: _sendInputEnabled,
                activeAudioMode: audio.ActiveMode,
                targetProcessId: audio.BoundProcessId,
                audioFormatDescription: audio.FormatDescription,
                recentLogs: logs));
        }
        else
        {
            Volatile.Write(ref _snapshot, CreateIdleSnapshot(logs));
        }

        NotifyStateChanged();
    }

    private RhythmSessionSnapshot CreateIdleSnapshot(IReadOnlyList<string>? logs = null) => new(
        IsRunning: false,
        Engine: new RhythmEngineStatus(RhythmRoundPhase.Waiting, [], [], _statusText),
        HostStartSeconds: null,
        ClockSeconds: 0,
        Vision: new RhythmVisionState(false, "未启动", 0),
        Turn: RhythmTurnState.Unknown,
        IsTargetForeground: _processDetector.IsGameForegroundCached(),
        SendInputEnabled: _sendInputEnabled,
        ActiveAudioMode: _useProcessLoopback ? RhythmAudioCaptureMode.ProcessLoopback : RhythmAudioCaptureMode.SystemLoopback,
        TargetProcessId: 0,
        AudioFormatDescription: "未采集",
        CompletedRounds: 0,
        DispatchedKeyCount: 0,
        RecentEvents: [],
        DemoOffsets: [],
        PendingQueue: [],
        RecentLogs: logs ?? [],
        PreviewPng: null);

    private void RecordLog(string level, string eventName, string detail)
    {
        switch (level)
        {
            case "Error":
                _logger.LogError("[RhythmGame] {Event} | {Detail}", eventName, detail);
                break;
            case "Warn":
                _logger.LogWarning("[RhythmGame] {Event} | {Detail}", eventName, detail);
                break;
            case "Debug":
                _logger.LogDebug("[RhythmGame] {Event} | {Detail}", eventName, detail);
                break;
            default:
                _logger.LogInformation("[RhythmGame] {Event} | {Detail}", eventName, detail);
                break;
        }

        if (level != "Debug")
        {
            string entry = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {eventName} | {detail}";
            lock (_logLock)
            {
                _recentLogs.Enqueue(entry);
                while (_recentLogs.Count > MaxUiLogEntries) _recentLogs.Dequeue();
            }
        }
    }

    private void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
