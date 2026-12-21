using System;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.GameTask.AutoFishing;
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
    public bool CacheMissing => RequiresIsland && !CacheState.CacheLoaded;
    public bool NeedsMapScan => RequiresIsland && CacheState.CacheLoaded && !CacheState.HasAtlas;
    public string CacheActionLabel => CacheState.CacheLoaded ? "刷新对齐" : "读取缓存";
    public bool CanReadCache => CanChangePatrol && NeedsCache && !CacheState.Loading && !ShowReadNotice;
    public bool CanStart => CanChangePatrol && !NeedsCache;
    public string IslandCacheStatus => CacheState.Hint ?? CacheState.Status;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanReadCache))]
    private bool _showReadNotice;
    [ObservableProperty] private bool _isStarting;

    protected IslandAwareViewModel(IIslandCacheSessionService cache)
    {
        Cache = cache;
        cache.Changed += OnCacheChanged;
    }

    protected static string DisplayStatus(string status, bool running, string activity)
    {
        if (status == AutoFishingService.NoFoodStatus) return status;
        if (status.Contains("截图失败")) return "截图失败";
        if (status.StartsWith("已保存")) return "截图已保存";
        if (status.Contains("模型") && (status.Contains("未") || status.Contains("失败") || status.Contains("安装")))
            return "识别资源未就绪";
        if (status.Contains("等待") && status.Contains("游戏")) return "等待游戏画面";
        if (status.Contains("失败") || status.Contains("异常") || status.Contains("中止")) return "任务中止，请检查游戏状态";
        if (running) return activity;
        if (status.Contains("已停止") || status.Contains("急停")) return "已停止";
        if (status.Contains("完成")) return "任务完成";
        if (status.Contains("正在运行") || status.Contains("其他导航")) return "其他任务运行中";
        if (status.Contains("无法") || status.Contains("未就绪")) return "暂时无法启动";
        return "待机";
    }

    protected void RefreshGate()
    {
        OnPropertyChanged(nameof(RequiresIsland));
        OnPropertyChanged(nameof(NeedsCache));
        OnPropertyChanged(nameof(CacheMissing));
        OnPropertyChanged(nameof(NeedsMapScan));
        OnPropertyChanged(nameof(CacheActionLabel));
        OnPropertyChanged(nameof(CanChangePatrol));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanReadCache));
        if (!RequiresIsland || CacheState.Consented) ShowReadNotice = false;
    }

    partial void OnIsStartingChanged(bool value) => RefreshGate();

    protected virtual void OnCacheSummaryChanged() { }

    private void OnCacheChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(OnCacheChanged);
            return;
        }
        OnPropertyChanged(nameof(CacheState));
        RefreshGate();
        OnCacheSummaryChanged();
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
