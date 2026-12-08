using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.RhythmGame;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class RhythmGamePageViewModel : ObservableObject
{
    private readonly IRhythmGameService _service;

    [ObservableProperty] private bool _sendInputEnabled;
    [ObservableProperty] private bool _useProcessLoopback;
    [ObservableProperty] private bool _firstBeatRecoveryEnabled;
    [ObservableProperty] private int _latencyOffsetMs;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string _phaseText = "等待 T";
    [ObservableProperty] private string _turnText = "未进入回合";
    [ObservableProperty] private string _audioChannelText = "未采集";
    [ObservableProperty] private string _audioDetailText = "点击「开始监听」启动进程级音频采集";
    [ObservableProperty] private string _visionStatusText = "未启动";
    [ObservableProperty] private string _foregroundText = "游戏未在前台";
    [ObservableProperty] private string _statsText = "0 轮 · 0 键";
    [ObservableProperty] private string _clockText = "0.000 s";
    [ObservableProperty] private string _gestureSummaryText = "回合横幅 + 主持人手势（底部按键仅判场景）";
    [ObservableProperty] private BitmapImage? _previewImage;

    [ObservableProperty] private IReadOnlyList<string> _recentEvents = [];
    [ObservableProperty] private IReadOnlyList<string> _demoOffsets = [];
    [ObservableProperty] private IReadOnlyList<string> _pendingQueue = [];
    [ObservableProperty] private IReadOnlyList<string> _recentLogs = [];

    public string RunningBadgeText => IsRunning ? "监听中" : "已就绪";
    public string ModeBadgeText => SendInputEnabled ? "按键模式 (SendInput)" : "观察模式";
    public bool CanStart => !IsRunning;
    public bool CanStop => IsRunning;
    public bool HasPreviewImage => PreviewImage is not null;

    public RhythmGamePageViewModel(IRhythmGameService service)
    {
        _service = service;
        _sendInputEnabled = service.SendInputEnabled;
        _useProcessLoopback = service.UseProcessLoopback;
        _firstBeatRecoveryEnabled = service.FirstBeatRecoveryEnabled;
        _latencyOffsetMs = service.LatencyOffsetMs;

        _service.StateChanged += OnServiceStateChanged;
        ApplySnapshot(_service.CurrentSnapshot);
    }

    partial void OnSendInputEnabledChanged(bool value)
    {
        _service.SendInputEnabled = value;
        OnPropertyChanged(nameof(ModeBadgeText));
    }

    partial void OnUseProcessLoopbackChanged(bool value) => _service.UseProcessLoopback = value;
    partial void OnFirstBeatRecoveryEnabledChanged(bool value) => _service.FirstBeatRecoveryEnabled = value;
    partial void OnLatencyOffsetMsChanged(int value) => _service.LatencyOffsetMs = value;

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(RunningBadgeText));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
    }

    partial void OnPreviewImageChanged(BitmapImage? value) => OnPropertyChanged(nameof(HasPreviewImage));

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        var snapshot = _service.CurrentSnapshot;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplySnapshot(snapshot);
        }
        else
        {
            dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
        }
    }

    private void ApplySnapshot(RhythmSessionSnapshot snap)
    {
        IsRunning = snap.IsRunning;
        StatusMessage = string.IsNullOrWhiteSpace(snap.Engine.Message) ? _service.StatusText : snap.Engine.Message;

        PhaseText = snap.Engine.Phase switch
        {
            RhythmRoundPhase.Recording => "示范录制中",
            RhythmRoundPhase.Replaying => "玩家回放中",
            _ => "等待 T"
        };

        TurnText = snap.Turn switch
        {
            RhythmTurnState.Host => "当前回合：主持人示范",
            RhythmTurnState.Player => "当前回合：玩家跟跳",
            _ => "当前回合：未识别"
        };

        if (!snap.IsRunning)
        {
            AudioChannelText = UseProcessLoopback ? "进程级 (待启动)" : "系统回环 (待启动)";
            AudioDetailText = "等待启动监听";
        }
        else if (snap.ActiveAudioMode == RhythmAudioCaptureMode.ProcessLoopback)
        {
            AudioChannelText = $"进程级 (PID {snap.TargetProcessId})";
            AudioDetailText = snap.AudioFormatDescription;
        }
        else
        {
            AudioChannelText = "系统全局回环";
            AudioDetailText = snap.AudioFormatDescription;
        }

        VisionStatusText = snap.Vision.IsGameScene
            ? $"已锁定 ({snap.Vision.Confidence * 100:F0}%)"
            : $"{snap.Vision.Phase}";
        ForegroundText = snap.IsTargetForeground ? "游戏窗口在前台" : "游戏窗口不在前台";
        GestureSummaryText = !snap.IsRunning
            ? "回合横幅 + 主持人手势（底部按键仅判场景）"
            : snap.LatestGesture is { } g
                ? $"当前姿态：{g.Kind} ({g.Score * 100:F0}% · 差值 {g.Margin:F2})"
                : snap.Vision.IsGameScene
                    ? "已锁定场景 · 等待主持人手势采样"
                    : "等待进入音游场景（底部按键仅用于场景判定）";
        StatsText = $"{snap.CompletedRounds} 轮 · {snap.DispatchedKeyCount} 键";
        ClockText = $"{snap.ClockSeconds:F3} s";

        RecentEvents = snap.RecentEvents.Count > 0 ? snap.RecentEvents : ["暂无识别事件"];
        DemoOffsets = snap.DemoOffsets.Count > 0 ? snap.DemoOffsets : ["暂无示范音符"];
        PendingQueue = snap.PendingQueue.Count > 0 ? snap.PendingQueue : ["当前无待触发按键"];
        RecentLogs = snap.RecentLogs.Count > 0 ? snap.RecentLogs.Take(12).ToArray() : ["日志将写入 data/logs/better_petit_planet.log"];

        if (snap.PreviewPng is { Length: > 0 })
        {
            PreviewImage = DecodeBitmap(snap.PreviewPng);
        }
        else if (!snap.IsRunning)
        {
            PreviewImage = null;
        }
    }

    private static BitmapImage? DecodeBitmap(byte[] pngBytes)
    {
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(pngBytes);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    [RelayCommand]
    private async Task StartListeningAsync()
    {
        StatusMessage = await _service.StartAsync();
        ApplySnapshot(_service.CurrentSnapshot);
    }

    [RelayCommand]
    private async Task StopListeningAsync()
    {
        StatusMessage = await _service.StopAsync();
        ApplySnapshot(_service.CurrentSnapshot);
    }

    [RelayCommand]
    private void OpenLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(_service.LogDirectoryPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = _service.LogDirectoryPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开日志目录失败: {ex.Message}";
        }
    }
}
