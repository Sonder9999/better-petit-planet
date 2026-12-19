using System;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public abstract partial class IslandAwareViewModel : ObservableObject
{
    protected readonly IIslandCacheSessionService Cache;
    public IslandCacheState CacheState => Cache.State;
    public abstract bool RequiresIsland { get; }
    public abstract bool CanChangePatrol { get; }
    public bool NeedsCache => RequiresIsland && !CacheState.Ready;
    public bool CanStart => CanChangePatrol && !NeedsCache;
    public string IslandCacheStatus => CacheState.Hint ?? CacheState.Status;
    [ObservableProperty] private bool _showReadNotice;
    [ObservableProperty] private bool _isStarting;

    protected IslandAwareViewModel(IIslandCacheSessionService cache)
    {
        Cache = cache;
        cache.Changed += OnCacheChanged;
    }

    protected void RefreshGate()
    {
        OnPropertyChanged(nameof(RequiresIsland));
        OnPropertyChanged(nameof(NeedsCache));
        OnPropertyChanged(nameof(CanChangePatrol));
        OnPropertyChanged(nameof(CanStart));
        if (!RequiresIsland || CacheState.Consented) ShowReadNotice = false;
    }

    partial void OnIsStartingChanged(bool value) => RefreshGate();

    private void OnCacheChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(OnCacheChanged);
            return;
        }
        RefreshGate();
        OnPropertyChanged(nameof(CacheState));
        OnPropertyChanged(nameof(IslandCacheStatus));
    }

    [RelayCommand]
    private async Task RequestCacheReadAsync()
    {
        if (!RequiresIsland || !CanChangePatrol || CacheState.Loading) return;
        if (!CacheState.Consented) ShowReadNotice = true;
        else await Cache.ReadAsync();
    }

    [RelayCommand]
    private void CancelCacheRead() => ShowReadNotice = false;

    [RelayCommand]
    private async Task ConfirmCacheReadAsync()
    {
        if (!ShowReadNotice || !RequiresIsland || !CanChangePatrol) return;
        ShowReadNotice = false;
        await Cache.ReadAsync(confirm: true);
    }
}
