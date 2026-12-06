using System.Collections.ObjectModel;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class LabModuleToggleRowViewModel : ObservableObject
{
    private readonly IVisionLabService _service;
    private readonly System.Action _onToggled;

    public string Id { get; }
    public string GroupTag { get; }
    public string Title { get; }
    public string Description { get; }

    [ObservableProperty] private bool _isEnabled;

    public LabModuleToggleRowViewModel(LabModuleToggleItem item, IVisionLabService service, System.Action onToggled)
    {
        _service = service;
        _onToggled = onToggled;
        Id = item.Id;
        GroupTag = item.GroupTag;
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

    public ObservableCollection<LabModuleToggleRowViewModel> Modules { get; } = [];

    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private bool _autoSaveAnomalySnapshots;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public string RegressionSummaryText => _service.RegressionSummaryText;
    public string AvgFrameLatencyText => _service.AvgFrameLatencyText;

    public VisionLabPageViewModel(IVisionLabService service)
    {
        _service = service;
        _showRoiOverlay = service.ShowRoiOverlay;
        _autoSaveAnomalySnapshots = service.AutoSaveAnomalySnapshots;
        _statusMessage = service.StatusText;
        _preview = service.GetPreviewSnapshot();

        foreach (var module in service.GetModules())
        {
            Modules.Add(new LabModuleToggleRowViewModel(module, service, () =>
            {
                Preview = _service.GetPreviewSnapshot();
            }));
        }
    }

    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;
    partial void OnAutoSaveAnomalySnapshotsChanged(bool value) => _service.AutoSaveAnomalySnapshots = value;

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();

    [RelayCommand]
    private async Task LoadTestVideoAsync() => StatusMessage = await _service.LoadTestVideoAsync();
}
