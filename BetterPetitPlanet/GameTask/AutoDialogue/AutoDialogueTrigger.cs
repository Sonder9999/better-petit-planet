using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.AutoDialogue;

/// <summary>
/// Unified real-time trigger for automatic dialogue and popup skipping.
/// Currently implements new-species settlement popup skipping; designed to host
/// additional dialogue handlers as they are adapted.
/// </summary>
public sealed class AutoDialogueTrigger : ITaskTrigger, IDisposable
{
    private readonly IConfigService _configService;
    private readonly GameProcessDetector _processDetector;
    private readonly ILogger<AutoDialogueTrigger>? _logger;
    private readonly Func<int, bool> _tryLeftClick;
    private readonly Func<long> _clockMs;
    private readonly Func<bool> _isForeground;
    private readonly object _gate = new();

    private volatile bool _isEnabled;
    private volatile bool _musicSuppressed;
    private int _closing;
    private int _disposed;

    private long _lastEvaluationTickMs = long.MinValue;
    private long _lastClickTickMs = long.MinValue;
    private long _backoffUntilTickMs = long.MinValue;
    private int _consecutiveClicks;
    private bool _backoffLogged;

    public string Name => "自动对话";
    public int Priority => 25;
    public Task Completion => Task.CompletedTask;

    public bool MusicSuppressed
    {
        get => _musicSuppressed;
        set
        {
            if (Volatile.Read(ref _closing) != 0) return;
            lock (_gate)
            {
                if (_musicSuppressed == value) return;
                _musicSuppressed = value;
                if (value) ResetSkipStateLocked();
            }
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (Volatile.Read(ref _closing) != 0) return;
            lock (_gate)
            {
                if (Volatile.Read(ref _closing) != 0) return;
                if (_isEnabled == value) return;
                _isEnabled = value;
                ResetSkipStateLocked();
                _logger?.LogInformation(value ? "自动对话功能已开启" : "自动对话功能已关闭");
                StateChanged?.Invoke(_isEnabled);
            }
        }
    }

    public event Action<bool>? StateChanged;

    public AutoDialogueTrigger(
        IConfigService configService,
        GameProcessDetector processDetector,
        ILogger<AutoDialogueTrigger>? logger = null,
        Func<int, bool>? tryLeftClick = null,
        Func<long>? clockMs = null,
        Func<bool>? isForeground = null)
    {
        _configService = configService;
        _processDetector = processDetector;
        _logger = logger;
        _tryLeftClick = tryLeftClick ?? (holdMs => AutomationInputHelper.TryLeftClick(_processDetector, holdMs: holdMs));
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _isForeground = isForeground ?? _processDetector.IsGameForegroundCached;

        _isEnabled = _configService.Config.AutoDialogue.Enabled;
    }

    public void OnCapture(CaptureContent content)
    {
        if (Volatile.Read(ref _closing) != 0 || MusicSuppressed || !IsEnabled || !content.IsValid)
            return;

        var config = _configService.Config.AutoDialogue;
        if (!config.SkipNewSpeciesPopup)
            return;

        if (!_configService.Config.General.RunInBackground && !_isForeground())
        {
            lock (_gate) ResetSkipStateLocked();
            return;
        }

        if (AutomationFrameHelper.IsF12Pressed())
            return;

        long now = _clockMs();
        int clickIntervalMs = Math.Max(80, config.ClickIntervalMs);

        lock (_gate)
        {
            if (_lastEvaluationTickMs != long.MinValue && now - _lastEvaluationTickMs < clickIntervalMs)
                return;
            _lastEvaluationTickMs = now;
        }

        try
        {
            var frame = content.Frame;
            if (frame is null || frame.Empty())
                return;

            var scene = SceneStateDetector.Detect(frame, new ToolWheelResult());

            lock (_gate)
            {
                if (Volatile.Read(ref _closing) != 0 || MusicSuppressed || !IsEnabled)
                    return;

                if (scene.State != GameSceneState.DialogueOrNewSpecies)
                {
                    if (_consecutiveClicks > 0)
                    {
                        _logger?.LogInformation("[AutoDialogue] 新品种弹窗已跳过 (共点击 {Clicks} 次)", _consecutiveClicks);
                    }
                    ResetSkipStateLocked();
                    return;
                }

                if (_backoffUntilTickMs != long.MinValue && now < _backoffUntilTickMs)
                    return;

                if (_backoffUntilTickMs != long.MinValue && now >= _backoffUntilTickMs)
                {
                    _backoffUntilTickMs = long.MinValue;
                    _consecutiveClicks = 0;
                    _backoffLogged = false;
                }

                int maxClicks = Math.Max(1, config.MaxConsecutiveClicks);
                if (_consecutiveClicks >= maxClicks)
                {
                    int backoffMs = Math.Max(1000, config.FailureBackoffMs);
                    _backoffUntilTickMs = now + backoffMs;
                    if (!_backoffLogged)
                    {
                        _backoffLogged = true;
                        _logger?.LogWarning(
                            "[AutoDialogue] 连续点击 {Clicks} 次后仍未退出弹窗状态 (ratio={Ratio:P0})，进入 {BackoffMs}ms 退避防止误点",
                            _consecutiveClicks, scene.DialogueBoxRatio, backoffMs);
                    }
                    return;
                }

                if (_lastClickTickMs != long.MinValue && now - _lastClickTickMs < clickIntervalMs)
                    return;

                int holdMs = Math.Clamp(config.ClickHoldMs, 15, 200);
                if (_tryLeftClick(holdMs))
                {
                    _consecutiveClicks++;
                    _lastClickTickMs = now;
                    _logger?.LogDebug(
                        "[AutoDialogue] 检测到新品种弹窗 (ratio={Ratio:P0})，点击左键跳过 #{Click}",
                        scene.DialogueBoxRatio, _consecutiveClicks);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Exception in AutoDialogueTrigger.OnCapture");
        }
    }

    private void ResetSkipStateLocked()
    {
        _consecutiveClicks = 0;
        _backoffUntilTickMs = long.MinValue;
        _backoffLogged = false;
    }

    public void RequestStop(long deadlineMs)
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        _isEnabled = false;
        _musicSuppressed = true;
        lock (_gate) ResetSkipStateLocked();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        RequestStop(Environment.TickCount64 + 2000);
    }
}
