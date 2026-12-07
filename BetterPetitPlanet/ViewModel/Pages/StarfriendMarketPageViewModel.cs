using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Market;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace BetterPetitPlanet.ViewModel.Pages;

public partial class MarketMyItemViewModel : ObservableObject
{
    public long ItemId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public int Price { get; init; }
    public int PriceMultiplier { get; init; }
    public bool HasMultiplier => PriceMultiplier > 0;
    public string MultiplierText => PriceMultiplier > 0 ? $"{PriceMultiplier}%" : string.Empty;
    public bool IsHighMultiplier => PriceMultiplier >= 120;
    public bool IsLowMultiplier => PriceMultiplier > 0 && PriceMultiplier < 80;

    [ObservableProperty]
    private BitmapImage? _iconImage;
}

public partial class MarketFilterChipViewModel : ObservableObject
{
    public long ItemId { get; init; }
    public string Label { get; init; } = string.Empty;
    public string IconUrl { get; set; } = string.Empty;
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconUrl) || IconImage != null;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private BitmapImage? _iconImage;

    partial void OnIconImageChanged(BitmapImage? value)
    {
        OnPropertyChanged(nameof(HasIcon));
    }
}

public partial class MarketBestPriceCardViewModel : ObservableObject
{
    public long ItemId { get; init; }
    public string ItemName { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public int HighestPrice { get; init; }
    public int EntryCount { get; init; }
    public string BestVisitCode { get; init; } = string.Empty;
    public int BestVisitCodePrice { get; init; }
    public string BestUid { get; init; } = string.Empty;
    public string BestNickname { get; init; } = string.Empty;

    public bool HasVisitCode => !string.IsNullOrWhiteSpace(BestVisitCode);
    public string SubText => HasVisitCode
        ? $"星空码最高 {BestVisitCodePrice} · {BestNickname}"
        : $"共 {EntryCount} 条 · {BestNickname}";

    [ObservableProperty]
    private BitmapImage? _iconImage;
}

public partial class MarketEntryCardViewModel : ObservableObject
{
    public string PublishId { get; init; } = string.Empty;
    public long ItemId { get; init; }
    public string ItemName { get; init; } = string.Empty;
    public string ItemIconUrl { get; init; } = string.Empty;
    public int Price { get; init; }
    public bool IsTopPrice { get; init; }
    public string PublisherUid { get; init; } = string.Empty;
    public string PublisherNickname { get; init; } = string.Empty;
    public string PublisherAvatarUrl { get; init; } = string.Empty;
    public string VisitCode { get; init; } = string.Empty;
    public bool HasVisitCode => !string.IsNullOrWhiteSpace(VisitCode);
    public bool StalePeriod { get; init; }
    public string PeriodBadgeText => StalePeriod ? "上一时段" : "当前时段";

    [ObservableProperty]
    private BitmapImage? _itemIconImage;

    [ObservableProperty]
    private BitmapImage? _avatarImage;
}

public partial class StarfriendMarketPageViewModel : ObservableObject, IDisposable
{
    private const string OfficialLogoUrl =
        "https://fastcdn.mihoyo.com/mi18n/hyg_cn/m20261106hy3hzi82dc/upload/92995761aa0c0a80bccdb5d7c9d67368_2965095755028656824.png";
    public const string OfficialMarketWebUrl =
        "https://act.mihoyo.com/planet/event/e20261204market-r3pqf8/index.html";

    private readonly IMarketService _marketService;
    private readonly MarketImageCacheService _imageCache;
    private readonly IConfigService _configService;
    private readonly ILogger<StarfriendMarketPageViewModel>? _logger;

    private readonly Dictionary<long, string> _itemIconMap = new();
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _toastTimer;
    private CancellationTokenSource? _loadCts;
    private List<MarketEntry> _rawEntries = [];
    private MarketHomeData? _homeData;
    private bool _initialized;

    public ObservableCollection<MarketMyItemViewModel> MyCurrentItems { get; } = [];
    public ObservableCollection<MarketFilterChipViewModel> FilterChips { get; } = [];
    public ObservableCollection<MarketBestPriceCardViewModel> BestPriceSummaries { get; } = [];
    public ObservableCollection<MarketEntryCardViewModel> VisibleEntries { get; } = [];

    [ObservableProperty]
    private BitmapImage? _officialLogoImage;

    [ObservableProperty]
    private BitmapImage? _playerAvatarImage;

    [ObservableProperty]
    private bool _isLoggedIn;

    [ObservableProperty]
    private bool _isCookiePanelExpanded;

    [ObservableProperty]
    private string _cookieInputText = string.Empty;

    [ObservableProperty]
    private string _cookieStatusText = "未配置 Cookie，请导入浏览器 Cookie JSON 或粘贴 Cookie 字符串";

    [ObservableProperty]
    private string _playerNickname = "未登录";

    [ObservableProperty]
    private string _playerUid = string.Empty;

    [ObservableProperty]
    private string _playerServerName = "露卡之心";

    [ObservableProperty]
    private string _myVisitCode = string.Empty;

    [ObservableProperty]
    private bool _hasMyVisitCode;

    [ObservableProperty]
    private MarketBoardType _selectedBoard = MarketBoardType.Crop;

    [ObservableProperty]
    private long _selectedFilterItemId;

    [ObservableProperty]
    private bool _onlyWithVisitCode;

    [ObservableProperty]
    private bool _hideStalePeriod = true;

    [ObservableProperty]
    private bool _sortByPriceDescending = true;

    [ObservableProperty]
    private bool _publishWithVisitCode = true;

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyMessage = string.Empty;

    [ObservableProperty]
    private string _statusBannerText = string.Empty;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _toastText = string.Empty;

    [ObservableProperty]
    private bool _showToast;

    [ObservableProperty]
    private string _countdownText = "--:--:--";

    [ObservableProperty]
    private string _refreshRuleHint = "每日 12:00 / 20:00 更新收购价";

    [ObservableProperty]
    private string _resultSummaryText = "暂无数据";

    [ObservableProperty]
    private bool _isEmptyResult = true;

    [ObservableProperty]
    private string _emptyStateTitle = "暂未加载市集数据";

    [ObservableProperty]
    private string _emptyStateDescription = "配置米哈游 Cookie 后即可查看今日菜市行情、筛选作物并一键复制高价星空码。";

    public bool IsCropBoardSelected => SelectedBoard == MarketBoardType.Crop;
    public bool IsSeedBoardSelected => SelectedBoard == MarketBoardType.Seed;
    public bool IsGoodsBoardSelected => SelectedBoard == MarketBoardType.Goods;
    public bool HasMyItems => MyCurrentItems.Count > 0;
    public bool HasBestPrices => BestPriceSummaries.Count > 0;

    public StarfriendMarketPageViewModel(
        IMarketService marketService,
        MarketImageCacheService imageCache,
        IConfigService configService,
        ILogger<StarfriendMarketPageViewModel>? logger = null)
    {
        _marketService = marketService;
        _imageCache = imageCache;
        _configService = configService;
        _logger = logger;

        var cfg = _configService.Config.Market;
        _onlyWithVisitCode = cfg.OnlyWithVisitCode;
        _hideStalePeriod = cfg.HideStalePeriod;
        _sortByPriceDescending = cfg.SortByPriceDescending;

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) => UpdateCountdownDisplay();
        _countdownTimer.Start();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _toastTimer.Tick += (_, _) =>
        {
            ShowToast = false;
            _toastTimer.Stop();
        };
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;

        _ = LoadOfficialLogoAsync();

        // 若尚未配置 Cookie，尝试从程序同级或父级目录自动探测 act.mihoyo.com_cookies.json
        if (!_marketService.HasConfiguredCookie)
        {
            TryAutoDetectLocalCookieFile();
        }

        if (_marketService.HasConfiguredCookie)
        {
            CookieStatusText = "已加载本地 Cookie 配置";
            IsCookiePanelExpanded = false;
            await RefreshAllAsync();
        }
        else
        {
            IsCookiePanelExpanded = true;
            UpdateEmptyState();
        }
    }

    private void TryAutoDetectLocalCookieFile()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "act.mihoyo.com_cookies.json"),
            Path.Combine(baseDir, "config", "act.mihoyo.com_cookies.json"),
            Path.Combine(baseDir, "data", "act.mihoyo.com_cookies.json"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "act.mihoyo.com_cookies.json")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "act.mihoyo.com_cookies.json")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "act.mihoyo.com_cookies.json"))
        ];

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                var parsed = MarketCookieParser.ParseFromFile(path);
                if (parsed.IsValid && parsed.HasAuthToken)
                {
                    _marketService.ApplyCookie(File.ReadAllText(path), path);
                    _logger?.LogInformation("自动探测并加载了本地 Cookie 文件: {Path}", path);
                    return;
                }
            }
        }
    }

    private async Task LoadOfficialLogoAsync()
    {
        var bmp = await _imageCache.GetImageAsync(OfficialLogoUrl, decodePixelWidth: 260);
        if (bmp != null)
        {
            OfficialLogoImage = bmp;
        }
    }

    [RelayCommand]
    private void ToggleCookiePanel()
    {
        IsCookiePanelExpanded = !IsCookiePanelExpanded;
    }

    [RelayCommand]
    private void OpenOfficialWeb()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = OfficialMarketWebUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusBannerText = $"打开官方市集网页失败: {ex.Message}";
            _logger?.LogWarning(ex, "打开好星友市集官方网页失败");
        }
    }

    [RelayCommand]
    private async Task ImportCookieFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择米哈游 Cookie 文件 (JSON 或 TXT)",
            Filter = "Cookie 文件 (*.json;*.txt)|*.json;*.txt|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string raw = await File.ReadAllTextAsync(dialog.FileName);
        var result = _marketService.ApplyCookie(raw, dialog.FileName);
        if (!result.IsValid)
        {
            HasError = true;
            StatusBannerText = result.ErrorMessage ?? "导入 Cookie 失败";
            return;
        }

        CookieInputText = string.Empty;
        CookieStatusText = $"已从文件导入 {result.CookieCount} 项 Cookie ({Path.GetFileName(dialog.FileName)})";
        IsCookiePanelExpanded = false;
        ShowInlineToast($"已导入 {result.CookieCount} 项 Cookie，正在刷新市集...");
        await RefreshAllAsync();
    }

    [RelayCommand]
    private async Task SavePastedCookieAsync()
    {
        if (string.IsNullOrWhiteSpace(CookieInputText))
        {
            HasError = true;
            StatusBannerText = "请先粘贴 Cookie 字符串或 JSON 内容";
            return;
        }

        var result = _marketService.ApplyCookie(CookieInputText);
        if (!result.IsValid)
        {
            HasError = true;
            StatusBannerText = result.ErrorMessage ?? "Cookie 解析失败";
            return;
        }

        CookieInputText = string.Empty;
        CookieStatusText = $"已保存 {result.CookieCount} 项 Cookie";
        IsCookiePanelExpanded = false;
        ShowInlineToast($"已保存 {result.CookieCount} 项 Cookie，正在刷新...");
        await RefreshAllAsync();
    }

    [RelayCommand]
    private void ClearSavedCookie()
    {
        _marketService.ClearCookie();
        IsLoggedIn = false;
        PlayerNickname = "未登录";
        PlayerUid = string.Empty;
        MyVisitCode = string.Empty;
        HasMyVisitCode = false;
        PlayerAvatarImage = null;
        _homeData = null;
        _rawEntries = [];
        MyCurrentItems.Clear();
        FilterChips.Clear();
        BestPriceSummaries.Clear();
        VisibleEntries.Clear();
        CookieStatusText = "已清除 Cookie";
        IsCookiePanelExpanded = true;
        OnPropertyChanged(nameof(HasMyItems));
        OnPropertyChanged(nameof(HasBestPrices));
        UpdateEmptyState();
        ShowInlineToast("已清除本地 Cookie");
    }

    [RelayCommand]
    private async Task SelectBoardAsync(string boardName)
    {
        var target = boardName switch
        {
            "Seed" => MarketBoardType.Seed,
            "Goods" => MarketBoardType.Goods,
            _ => MarketBoardType.Crop
        };

        if (SelectedBoard == target && FilterChips.Count > 0)
        {
            return;
        }

        SelectedBoard = target;
        SelectedFilterItemId = 0;
        OnPropertyChanged(nameof(IsCropBoardSelected));
        OnPropertyChanged(nameof(IsSeedBoardSelected));
        OnPropertyChanged(nameof(IsGoodsBoardSelected));

        RebuildMyItemsFromHome();
        UpdateCountdownDisplay();

        if (_marketService.HasConfiguredCookie)
        {
            await LoadBoardFiltersAndListAsync();
        }
        else
        {
            UpdateEmptyState();
        }
    }

    [RelayCommand]
    private async Task SelectFilterChipAsync(MarketFilterChipViewModel? chip)
    {
        if (chip == null) return;
        if (SelectedFilterItemId == chip.ItemId && VisibleEntries.Count > 0) return;

        SelectedFilterItemId = chip.ItemId;
        foreach (var item in FilterChips)
        {
            item.IsSelected = item.ItemId == chip.ItemId;
        }

        if (_marketService.HasConfiguredCookie)
        {
            await RefreshBatchAsync();
        }
    }

    [RelayCommand]
    private async Task RefreshAllAsync()
    {
        if (!_marketService.HasConfiguredCookie)
        {
            IsCookiePanelExpanded = true;
            HasError = true;
            StatusBannerText = "请先导入或粘贴米哈游 Cookie";
            return;
        }

        var ct = ResetLoadCts();
        IsBusy = true;
        HasError = false;
        StatusBannerText = string.Empty;
        BusyMessage = "正在同步角色信息与今日菜市...";

        try
        {
            var homeTask = _marketService.GetShopHomeAsync(ct);
            var filtersTask = _marketService.GetAllFilterOptionsAsync(SelectedBoard, ct);
            var listTask = _marketService.GetMarketListAsync(SelectedBoard, SelectedFilterItemId, ct);

            await Task.WhenAll(homeTask, filtersTask, listTask);

            _homeData = await homeTask;
            var filters = await filtersTask;
            var list = await listTask;

            ApplyHomeData(_homeData);
            CacheItemIcons(list.Entries);
            RebuildFilterChips(filters, list.Entries);
            ApplyMarketEntries(list.Entries);
            UpdateCountdownDisplay();

            IsLoggedIn = true;
            CookieStatusText = $"已登录 · {PlayerNickname} (UID: {PlayerUid})";
        }
        catch (OperationCanceledException)
        {
            // superseded by newer request
        }
        catch (MarketApiException ex)
        {
            HandleApiError(ex);
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusBannerText = $"请求失败: {ex.Message}";
            _logger?.LogError(ex, "刷新好星友市集失败");
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task RefreshBatchAsync()
    {
        if (!_marketService.HasConfiguredCookie)
        {
            IsCookiePanelExpanded = true;
            return;
        }

        var ct = ResetLoadCts();
        IsBusy = true;
        HasError = false;
        StatusBannerText = string.Empty;
        BusyMessage = "正在换一批...";

        try
        {
            var list = await _marketService.GetMarketListAsync(SelectedBoard, SelectedFilterItemId, ct);
            CacheItemIcons(list.Entries);
            SyncMissingFilterChipsFromEntries(list.Entries);
            ApplyMarketEntries(list.Entries);
        }
        catch (OperationCanceledException)
        {
        }
        catch (MarketApiException ex)
        {
            HandleApiError(ex);
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusBannerText = $"换一批失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task ScanBestPricesAsync()
    {
        if (!_marketService.HasConfiguredCookie)
        {
            IsCookiePanelExpanded = true;
            return;
        }

        int batchCount = Math.Clamp(_configService.Config.Market.ScanBatchCount, 2, 5);
        var ct = ResetLoadCts();
        IsBusy = true;
        HasError = false;
        StatusBannerText = string.Empty;
        BusyMessage = $"正在连扫 {batchCount} 批寻找最高价 (0/{batchCount})...";

        try
        {
            var progress = new Progress<int>(done =>
            {
                BusyMessage = $"正在连扫 {batchCount} 批寻找最高价 ({done}/{batchCount})...";
            });

            var scanned = await _marketService.ScanMultipleBatchesAsync(
                SelectedBoard, SelectedFilterItemId, batchCount, progress, ct);

            CacheItemIcons(scanned.Entries);
            SyncMissingFilterChipsFromEntries(scanned.Entries);
            ApplyMarketEntries(scanned.Entries);
            ShowInlineToast($"已连扫 {batchCount} 批，共汇总 {scanned.Entries.Count} 条去重行情");
        }
        catch (OperationCanceledException)
        {
        }
        catch (MarketApiException ex)
        {
            HandleApiError(ex);
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusBannerText = $"扫描最高价失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private async Task PublishMyMarketAsync()
    {
        if (!_marketService.HasConfiguredCookie || SelectedBoard == MarketBoardType.Goods)
        {
            return;
        }

        IsBusy = true;
        HasError = false;
        BusyMessage = "正在发布我的今日行情到好星友市集...";
        try
        {
            await _marketService.PublishMyMarketAsync(SelectedBoard, PublishWithVisitCode);
            ShowInlineToast("分享到「好星友市集」成功！");
        }
        catch (MarketApiException ex)
        {
            HandleApiError(ex);
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusBannerText = $"发布失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    [RelayCommand]
    private void CopyVisitCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        CopyToClipboard(code, $"已复制星空码：{code}");
    }

    [RelayCommand]
    private void CopyUid(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        CopyToClipboard(uid, $"已复制 UID：{uid}");
    }

    [RelayCommand]
    private void CopyMyVisitCode()
    {
        if (!HasMyVisitCode) return;
        CopyToClipboard(MyVisitCode, $"已复制我的星空码：{MyVisitCode}");
    }

    partial void OnOnlyWithVisitCodeChanged(bool value)
    {
        _configService.Config.Market.OnlyWithVisitCode = value;
        _configService.Save();
        RebuildVisibleEntries();
    }

    partial void OnHideStalePeriodChanged(bool value)
    {
        _configService.Config.Market.HideStalePeriod = value;
        _configService.Save();
        RebuildVisibleEntries();
    }

    partial void OnSortByPriceDescendingChanged(bool value)
    {
        _configService.Config.Market.SortByPriceDescending = value;
        _configService.Save();
        RebuildVisibleEntries();
    }

    partial void OnSearchKeywordChanged(string value)
    {
        RebuildVisibleEntries();
    }

    private async Task LoadBoardFiltersAndListAsync()
    {
        var ct = ResetLoadCts();
        IsBusy = true;
        HasError = false;
        StatusBannerText = string.Empty;
        BusyMessage = $"正在加载{SelectedBoard.ToDisplayName()}...";

        try
        {
            var filtersTask = _marketService.GetAllFilterOptionsAsync(SelectedBoard, ct);
            var listTask = _marketService.GetMarketListAsync(SelectedBoard, SelectedFilterItemId, ct);
            await Task.WhenAll(filtersTask, listTask);

            var filters = await filtersTask;
            var list = await listTask;
            CacheItemIcons(list.Entries);
            RebuildFilterChips(filters, list.Entries);
            ApplyMarketEntries(list.Entries);
        }
        catch (OperationCanceledException)
        {
        }
        catch (MarketApiException ex)
        {
            HandleApiError(ex);
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusBannerText = $"加载失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    private void ApplyHomeData(MarketHomeData home)
    {
        if (home.Player != null)
        {
            PlayerNickname = home.Player.CleanNickname;
            PlayerUid = home.Player.Uid;
            PlayerServerName = home.Player.ServerDisplayName;
            _ = LoadPlayerAvatarAsync(home.Player.AvatarUrl);
        }

        if (home.VisitCode is { Available: true } vc && !string.IsNullOrWhiteSpace(vc.Code))
        {
            MyVisitCode = vc.Code;
            HasMyVisitCode = true;
        }
        else
        {
            MyVisitCode = string.Empty;
            HasMyVisitCode = false;
        }

        foreach (var item in home.Crops.Concat(home.Seeds).Concat(home.Goods))
        {
            if (item.ItemId > 0 && !string.IsNullOrWhiteSpace(item.IconUrl))
            {
                _itemIconMap[item.ItemId] = item.IconUrl;
            }
        }

        RebuildMyItemsFromHome();
    }

    private void RebuildMyItemsFromHome()
    {
        MyCurrentItems.Clear();
        if (_homeData == null)
        {
            OnPropertyChanged(nameof(HasMyItems));
            return;
        }

        var list = SelectedBoard switch
        {
            MarketBoardType.Seed => _homeData.Seeds,
            MarketBoardType.Goods => _homeData.Goods,
            _ => _homeData.Crops
        };

        foreach (var item in list)
        {
            var vm = new MarketMyItemViewModel
            {
                ItemId = item.ItemId,
                Name = item.Name,
                IconUrl = item.IconUrl,
                Price = item.Price,
                PriceMultiplier = item.PriceMultiplier,
                IconImage = _imageCache.TryGetCached(item.IconUrl)
            };
            MyCurrentItems.Add(vm);
            if (vm.IconImage == null && !string.IsNullOrWhiteSpace(vm.IconUrl))
            {
                _ = LoadImageIntoAsync(vm.IconUrl, 56, img => vm.IconImage = img);
            }
        }

        OnPropertyChanged(nameof(HasMyItems));
    }

    private void RebuildFilterChips(IReadOnlyList<MarketFilterOption> apiOptions, IReadOnlyList<MarketEntry> entries)
    {
        FilterChips.Clear();

        var allChip = new MarketFilterChipViewModel
        {
            ItemId = 0,
            Label = "全部",
            IsSelected = SelectedFilterItemId == 0
        };
        FilterChips.Add(allChip);

        var added = new HashSet<long>();
        foreach (var opt in apiOptions)
        {
            if (opt.Id <= 0 || !added.Add(opt.Id)) continue;
            AddFilterChip(opt.Id, opt.Value);
        }

        // 兜底：若 home 或 market/list 出现了新上架但 filter_options 尚未返回的物品，也自动补齐
        if (_homeData != null)
        {
            var homeItems = SelectedBoard switch
            {
                MarketBoardType.Seed => _homeData.Seeds,
                MarketBoardType.Goods => _homeData.Goods,
                _ => _homeData.Crops
            };
            foreach (var hi in homeItems)
            {
                if (hi.ItemId > 0 && added.Add(hi.ItemId))
                {
                    AddFilterChip(hi.ItemId, hi.Name);
                }
            }
        }

        foreach (var entry in entries)
        {
            if (entry.Item.ItemId > 0 && added.Add(entry.Item.ItemId))
            {
                AddFilterChip(entry.Item.ItemId, entry.Item.Name);
            }
        }
    }

    private void SyncMissingFilterChipsFromEntries(IReadOnlyList<MarketEntry> entries)
    {
        var existing = FilterChips.Select(c => c.ItemId).ToHashSet();
        foreach (var entry in entries)
        {
            if (entry.Item.ItemId > 0 && existing.Add(entry.Item.ItemId))
            {
                AddFilterChip(entry.Item.ItemId, entry.Item.Name);
            }
        }

        // 补充之前尚未拿到图标的芯片
        foreach (var chip in FilterChips)
        {
            if (chip.ItemId > 0 && string.IsNullOrWhiteSpace(chip.IconUrl) && _itemIconMap.TryGetValue(chip.ItemId, out var url))
            {
                chip.IconUrl = url;
                _ = LoadImageIntoAsync(url, 36, img => chip.IconImage = img);
            }
        }
    }

    private void AddFilterChip(long itemId, string label)
    {
        _itemIconMap.TryGetValue(itemId, out var iconUrl);
        var chip = new MarketFilterChipViewModel
        {
            ItemId = itemId,
            Label = label,
            IconUrl = iconUrl ?? string.Empty,
            IsSelected = SelectedFilterItemId == itemId,
            IconImage = _imageCache.TryGetCached(iconUrl)
        };
        FilterChips.Add(chip);

        if (chip.IconImage == null && !string.IsNullOrWhiteSpace(iconUrl))
        {
            _ = LoadImageIntoAsync(iconUrl, 36, img => chip.IconImage = img);
        }
    }

    private void CacheItemIcons(IEnumerable<MarketEntry> entries)
    {
        foreach (var e in entries)
        {
            if (e.Item.ItemId > 0 && !string.IsNullOrWhiteSpace(e.Item.IconUrl))
            {
                _itemIconMap[e.Item.ItemId] = e.Item.IconUrl;
            }
        }
    }

    private void ApplyMarketEntries(List<MarketEntry> entries)
    {
        _rawEntries = entries;
        RebuildBestPrices();
        RebuildVisibleEntries();
    }

    private void RebuildBestPrices()
    {
        BestPriceSummaries.Clear();
        var summaries = _marketService.SummarizeBestPrices(_rawEntries, HideStalePeriod);
        foreach (var s in summaries)
        {
            string iconUrl = !string.IsNullOrWhiteSpace(s.IconUrl)
                ? s.IconUrl
                : (_itemIconMap.TryGetValue(s.ItemId, out var mapped) ? mapped : string.Empty);

            var card = new MarketBestPriceCardViewModel
            {
                ItemId = s.ItemId,
                ItemName = s.ItemName,
                IconUrl = iconUrl,
                HighestPrice = s.HighestPrice,
                EntryCount = s.EntryCount,
                BestVisitCode = s.BestEntryWithVisitCode?.VisitCode ?? string.Empty,
                BestVisitCodePrice = s.BestEntryWithVisitCode?.Item.Price ?? 0,
                BestUid = s.BestEntryWithVisitCode?.Publisher.Uid ?? s.BestEntry?.Publisher.Uid ?? string.Empty,
                BestNickname = s.BestEntryWithVisitCode?.Publisher.CleanNickname ?? s.BestEntry?.Publisher.CleanNickname ?? string.Empty,
                IconImage = _imageCache.TryGetCached(iconUrl)
            };
            BestPriceSummaries.Add(card);

            if (card.IconImage == null && !string.IsNullOrWhiteSpace(iconUrl))
            {
                _ = LoadImageIntoAsync(iconUrl, 48, img => card.IconImage = img);
            }
        }

        OnPropertyChanged(nameof(HasBestPrices));
    }

    private void RebuildVisibleEntries()
    {
        VisibleEntries.Clear();
        var filtered = _marketService.FilterAndSortEntries(
            _rawEntries,
            filterItemId: 0, // 已由服务端按 SelectedFilterItemId 过滤，这里保留全部客户端筛选条件
            onlyWithVisitCode: OnlyWithVisitCode,
            hideStalePeriod: HideStalePeriod,
            sortByPriceDescending: SortByPriceDescending,
            searchKeyword: SearchKeyword);

        int topPrice = filtered.Count > 0 ? filtered.Max(e => e.Item.Price) : 0;

        foreach (var e in filtered)
        {
            var card = new MarketEntryCardViewModel
            {
                PublishId = e.PublishId,
                ItemId = e.Item.ItemId,
                ItemName = e.Item.Name,
                ItemIconUrl = e.Item.IconUrl,
                Price = e.Item.Price,
                IsTopPrice = topPrice > 0 && e.Item.Price == topPrice,
                PublisherUid = e.Publisher.Uid,
                PublisherNickname = e.Publisher.CleanNickname,
                PublisherAvatarUrl = e.Publisher.AvatarUrl,
                VisitCode = e.VisitCode,
                StalePeriod = e.StalePeriod,
                ItemIconImage = _imageCache.TryGetCached(e.Item.IconUrl),
                AvatarImage = _imageCache.TryGetCached(e.Publisher.AvatarUrl)
            };
            VisibleEntries.Add(card);

            if (card.ItemIconImage == null && !string.IsNullOrWhiteSpace(card.ItemIconUrl))
            {
                _ = LoadImageIntoAsync(card.ItemIconUrl, 56, img => card.ItemIconImage = img);
            }

            if (card.AvatarImage == null && !string.IsNullOrWhiteSpace(card.PublisherAvatarUrl))
            {
                _ = LoadImageIntoAsync(card.PublisherAvatarUrl, 48, img => card.AvatarImage = img);
            }
        }

        int withCodeCount = filtered.Count(e => e.HasVisitCode);
        ResultSummaryText = filtered.Count > 0
            ? $"当前显示 {filtered.Count} 条（含星空码 {withCodeCount} 条 · 最高价 {topPrice}）"
            : "当前筛选条件下暂无条目";
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        IsEmptyResult = VisibleEntries.Count == 0;
        if (!_marketService.HasConfiguredCookie)
        {
            EmptyStateTitle = "请先配置米哈游 Cookie";
            EmptyStateDescription = "点击右上角「Cookie 设置」，导入导出的 JSON 文件或粘贴浏览器 Cookie 即可接入好星友市集。";
        }
        else if (SelectedBoard == MarketBoardType.Goods)
        {
            EmptyStateTitle = "商店看板刷新中";
            EmptyStateDescription = "官方「格连商店」市集看板当前暂无公开条目，后续开放后将自动展示。";
        }
        else if (SelectedBoard == MarketBoardType.Seed)
        {
            EmptyStateTitle = "园艺看板暂无发布";
            EmptyStateDescription = "当前时段暂无星友分享「缤纷园艺」种子情报，可稍后点击「换一批」重试。";
        }
        else if (_rawEntries.Count > 0 && VisibleEntries.Count == 0)
        {
            EmptyStateTitle = "没有符合筛选条件的条目";
            EmptyStateDescription = "试试关闭「仅看有星空码」或清空搜索词，也可以点击「换一批 / 扫最高价」。";
        }
        else
        {
            EmptyStateTitle = "菜价统计中……";
            EmptyStateDescription = "点击「换一批」或「扫最高价」拉取最新的好星友菜市收购价。";
        }
    }

    private void UpdateCountdownDisplay()
    {
        if (_homeData == null)
        {
            CountdownText = "--:--:--";
            return;
        }

        MarketCountdown? cd = SelectedBoard switch
        {
            MarketBoardType.Seed => _homeData.SeedCountdown,
            MarketBoardType.Goods => _homeData.GoodsCountdown,
            _ => _homeData.CropCountdown
        };

        RefreshRuleHint = SelectedBoard == MarketBoardType.Crop
            ? "周期内每日 12:00 / 20:00 更新收购价"
            : "每日 06:00 刷新";

        if (cd == null || cd.RefreshEndTime <= 0)
        {
            CountdownText = "--:--:--";
            return;
        }

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long remain = Math.Max(0, cd.RefreshEndTime - nowUnix);
        var ts = TimeSpan.FromSeconds(remain);
        CountdownText = $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void HandleApiError(MarketApiException ex)
    {
        HasError = true;
        if (ex.IsAuthError)
        {
            IsLoggedIn = false;
            IsCookiePanelExpanded = true;
            StatusBannerText = $"登录态已失效 ({ex.Message})，请重新导入最新的米哈游 Cookie";
        }
        else
        {
            StatusBannerText = $"接口提示: {ex.Message} (retcode={ex.Retcode})";
        }
    }

    private async Task LoadPlayerAvatarAsync(string? url)
    {
        var bmp = await _imageCache.GetImageAsync(url, decodePixelWidth: 64);
        if (bmp != null)
        {
            PlayerAvatarImage = bmp;
        }
    }

    private async Task LoadImageIntoAsync(string url, int decodeWidth, Action<BitmapImage> setter)
    {
        var bmp = await _imageCache.GetImageAsync(url, decodePixelWidth: decodeWidth);
        if (bmp != null)
        {
            setter(bmp);
        }
    }

    private void CopyToClipboard(string text, string toast)
    {
        try
        {
            Clipboard.SetText(text);
            ShowInlineToast(toast);
        }
        catch (Exception ex)
        {
            HasError = true;
            StatusBannerText = $"复制到剪贴板失败: {ex.Message}";
        }
    }

    private void ShowInlineToast(string message)
    {
        ToastText = message;
        ShowToast = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private CancellationToken ResetLoadCts()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        return _loadCts.Token;
    }

    public void Dispose()
    {
        _countdownTimer.Stop();
        _toastTimer.Stop();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
    }
}
