using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class DailyRoutineTaskRowViewModel : ObservableObject
{
    private readonly IDailyRoutineService _service;
    private readonly System.Action _onChanged;

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public string StaminaTag { get; }
    public bool IsZeroStamina { get; }

    [ObservableProperty] private bool _isEnabled;

    public DailyRoutineTaskRowViewModel(DailyRoutineTaskItem item, IDailyRoutineService service, System.Action onChanged)
    {
        _service = service;
        _onChanged = onChanged;
        Id = item.Id;
        Title = item.Title;
        Description = item.Description;
        StaminaTag = item.StaminaTag;
        IsZeroStamina = item.IsZeroStamina;
        _isEnabled = item.IsEnabled;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        _service.SetTaskEnabled(Id, value);
        _onChanged();
    }
}

public partial class DailyRoutinePageViewModel : ObservableObject
{
    private readonly IDailyRoutineService _service;

    public ObservableCollection<DailyRoutineTaskRowViewModel> Tasks { get; } = [];

    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;

    public string EstimatedStaminaText => _service.EstimatedStaminaText;
    public string EnabledTaskCountText => $"{Tasks.Count(t => t.IsEnabled)} 项";
    public string EnabledTaskBreakdownText =>
        $"{Tasks.Count(t => t.IsEnabled && t.IsZeroStamina)} 项零体力 + {Tasks.Count(t => t.IsEnabled && !t.IsZeroStamina)} 项耗体力";

    public DailyRoutinePageViewModel(IDailyRoutineService service)
    {
        _service = service;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;

        foreach (var task in service.GetTasks())
        {
            Tasks.Add(new DailyRoutineTaskRowViewModel(task, service, () =>
            {
                OnPropertyChanged(nameof(EnabledTaskCountText));
                OnPropertyChanged(nameof(EnabledTaskBreakdownText));
            }));
        }
    }

    [RelayCommand]
    private async Task RunAllDailyAsync()
    {
        StatusMessage = await _service.StartAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task SavePresetAsync() => StatusMessage = await _service.SavePresetAsync();
}
