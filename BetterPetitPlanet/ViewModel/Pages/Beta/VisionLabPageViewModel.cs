using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class LabModuleToggleRowViewModel : ObservableObject
{
    private readonly IVisionLabService _service;
    private readonly Action _onToggled;

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }

    [ObservableProperty] private bool _isEnabled;

    public LabModuleToggleRowViewModel(LabModuleToggleItem item, IVisionLabService service, Action onToggled)
    {
        _service = service;
        _onToggled = onToggled;
        Id = item.Id;
        Title = item.Title;
        Description = item.Description;
        _isEnabled = item.IsEnabled;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        _service.SetModuleEnabled(Id, value);
        _onToggled();
    }
}

public partial class VisionLabPageViewModel : ObservableObject
{
    private readonly IVisionLabService _service;

    public ObservableCollection<LabModuleToggleRowViewModel> YoloModules { get; } = [];
    public ObservableCollection<LabModuleToggleRowViewModel> BaseModules { get; } = [];

    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public VisionLabPageViewModel(IVisionLabService service)
    {
        _service = service;
        _showRoiOverlay = service.ShowRoiOverlay;
        _statusMessage = service.StatusText;
        _preview = service.GetPreviewSnapshot();

        foreach (var module in service.GetModules())
        {
            var row = new LabModuleToggleRowViewModel(module, service, RefreshFromService);
            if (module.Id == "yolo_flower")
                YoloModules.Add(row);
            else if (module.Id == "collectible")
                BaseModules.Add(row);
        }

        _service.StateChanged += OnServiceStateChanged;
    }

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(RefreshFromService);
            return;
        }
        RefreshFromService();
    }

    private void RefreshFromService()
    {
        StatusMessage = _service.StatusText;
        Preview = _service.GetPreviewSnapshot();
    }

    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartLivePreviewAsync()
    {
        StatusMessage = await _service.StartAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task StopLivePreviewAsync()
    {
        StatusMessage = await _service.StopAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
