using System.Collections.Generic;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class RhythmGamePageViewModel : ObservableObject
{
    private readonly IRhythmGameService _service;

    [ObservableProperty] private bool _sendInputEnabled;
    [ObservableProperty] private bool _firstBeatRecoveryEnabled;
    [ObservableProperty] private int _latencyOffsetMs;
    [ObservableProperty] private string _mainConfigPath;
    [ObservableProperty] private string _audioProfilePath;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;

    public string ModeBadgeText => SendInputEnabled ? "按键模式 (SendInput)" : "观察模式";
    public int PerfectCount => _service.PerfectCount;
    public int GoodCount => _service.GoodCount;
    public int MissCount => _service.MissCount;
    public IReadOnlyList<string> RecentEvents => _service.RecentEvents;
    public IReadOnlyList<string> DemoOffsets => _service.DemoOffsets;
    public IReadOnlyList<string> PendingQueue => _service.PendingQueue;
    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

    public RhythmGamePageViewModel(IRhythmGameService service)
    {
        _service = service;
        _sendInputEnabled = service.SendInputEnabled;
        _firstBeatRecoveryEnabled = service.FirstBeatRecoveryEnabled;
        _latencyOffsetMs = service.LatencyOffsetMs;
        _mainConfigPath = service.MainConfigPath;
        _audioProfilePath = service.AudioProfilePath;
        _showRoiOverlay = service.ShowRoiOverlay;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;
    }

    partial void OnSendInputEnabledChanged(bool value)
    {
        _service.SendInputEnabled = value;
        OnPropertyChanged(nameof(ModeBadgeText));
    }

    partial void OnFirstBeatRecoveryEnabledChanged(bool value) => _service.FirstBeatRecoveryEnabled = value;
    partial void OnLatencyOffsetMsChanged(int value) => _service.LatencyOffsetMs = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartListeningAsync()
    {
        StatusMessage = await _service.StartAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task StopListeningAsync()
    {
        StatusMessage = await _service.StopAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task ReloadConfigAsync() => StatusMessage = await _service.ReloadConfigAsync();

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();

    [RelayCommand]
    private async Task ToggleRecordingAsync() => StatusMessage = await _service.ToggleRecordingAsync();
}
