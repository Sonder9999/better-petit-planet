using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using BetterPetitPlanet.Core.DataSources.Mocks;
using MarketImageCacheService = BetterPetitPlanet.Core.Market.MarketImageCacheService;
using MarketNicknameFormatter = BetterPetitPlanet.Core.Market.MarketNicknameFormatter;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages;

public sealed partial class MarketListingCardItem : ObservableObject
{
    public string PublishId { get; init; } = string.Empty;
    public int ItemId { get; init; }
    public int Rank { get; init; }
    public bool IsTopThree => Rank is >= 1 and <= 3;
    public string RankBadge => Rank is >= 1 and <= 3 ? $"TOP {Rank}" : $"#{Rank}";
    public string ItemName { get; init; } = string.Empty;
    public string ItemGlyph => string.IsNullOrEmpty(ItemName) ? "市" : ItemName[..1];
    public string ItemIconUrl { get; init; } = string.Empty;
    public int Price { get; init; }
    public string PriceText => $"{Price}";
    public string PublisherUid { get; init; } = string.Empty;
    public bool HasUid => !string.IsNullOrWhiteSpace(PublisherUid);
    public string PublisherNickname { get; init; } = string.Empty;
    public string PublisherSummary => $"岛主 {PublisherNickname}";
    public string VisitCode { get; init; } = string.Empty;
    public bool HasVisitCode => !string.IsNullOrWhiteSpace(VisitCode);

    [ObservableProperty]
    private BitmapImage? _itemIcon;

    public bool HasItemIcon => ItemIcon is not null;

    [ObservableProperty]
    private bool _isCopied;

    [ObservableProperty]
    private bool _isUidCopied;

    public string CopyButtonText => IsCopied ? "已复制" : "复制星空码";
    public string CopyUidButtonText => IsUidCopied ? "已复制" : "复制UID";

    partial void OnItemIconChanged(BitmapImage? value)
    {
        OnPropertyChanged(nameof(HasItemIcon));
    }

    partial void OnIsCopiedChanged(bool value)
    {
        OnPropertyChanged(nameof(CopyButtonText));
    }

    partial void OnIsUidCopiedChanged(bool value)
    {
        OnPropertyChanged(nameof(CopyUidButtonText));
    }
}

public sealed partial class MarketMyCropCardItem : ObservableObject
{
    public int ItemId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Glyph => string.IsNullOrEmpty(Name) ? "市" : Name[..1];
    public string IconUrl { get; init; } = string.Empty;
    public int Price { get; init; }
    public string PriceText => $"{Price}";

    [ObservableProperty]
    private BitmapImage? _icon;

    public bool HasIcon => Icon is not null;

    partial void OnIconChanged(BitmapImage? value)
    {
        OnPropertyChanged(nameof(HasIcon));
    }
}

public partial class StarfriendMarketPageViewModel : ObservableObject
{
    private readonly IMarketDataService _marketService;
    private readonly IMihoyoQrLoginLauncher? _qrLoginLauncher;
    private readonly MarketImageCacheService? _imageCacheService;
    private readonly MarketBestPriceCacheStore? _bestPriceCache;
    private readonly IConfigService? _configService;
    private readonly DispatcherTimer _countdownTimer;
    private CancellationTokenSource? _scanCts;
    private long _activeRefreshEndUnix;
    private bool _initialized;
    private bool _suppressConfigPersist;

    public ObservableCollection<MarketFilterOption> FilterOptions { get; } = [];
    public ObservableCollection<MarketListingCardItem> Listings { get; } = [];
    public ObservableCollection<MarketListingCardItem> TopThreeListings { get; } = [];
    public ObservableCollection<MarketMyCropCardItem> MyCrops { get; } = [];

    [ObservableProperty]
    private MarketBoardType _selectedBoard = MarketBoardType.Crop;

    [ObservableProperty]
    private bool _isAssistantTab;

    [ObservableProperty]
    private MarketFilterOption? _selectedFilter;

    [ObservableProperty]
    private MarketAuthState _authState = MarketAuthState.Unknown;

    [ObservableProperty]
    private string _playerSummary = "未连接账号";

    [ObservableProperty]
    private string _playerTooltip = string.Empty;

    [ObservableProperty]
    private string _playerInitial = "星";

    [ObservableProperty]
    private string _myVisitCode = string.Empty;

    public bool HasMyVisitCode => !string.IsNullOrWhiteSpace(MyVisitCode);

    [ObservableProperty]
    private BitmapImage? _playerAvatar;

    public bool HasPlayerAvatar => PlayerAvatar is not null;

    [ObservableProperty]
    private bool _shareWithVisitCode = true;

    [ObservableProperty]
    private bool _autoShareDaily;

    [ObservableProperty]
    private bool _isSharing;

    [ObservableProperty]
    private string _shareStatusMessage = string.Empty;

    public bool HasShareStatus => !string.IsNullOrWhiteSpace(ShareStatusMessage);

    [ObservableProperty]
    private string _countdownText = "--:--:--";

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool IsStatusBannerVisible => !IsScanning && HasStatusMessage;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private int _scanCompletedBatches;

    [ObservableProperty]
    private int _scanTotalBatches = 5;

    public bool IsCropBoard
    {
        get => !IsAssistantTab && SelectedBoard == MarketBoardType.Crop;
        set
        {
            if (value)
            {
                if (IsAssistantTab)
                {
                    IsAssistantTab = false;
                }
                if (SelectedBoard != MarketBoardType.Crop)
                {
                    SelectedBoard = MarketBoardType.Crop;
                }
            }
        }
    }

    public bool IsSeedBoard
    {
        get => !IsAssistantTab && SelectedBoard == MarketBoardType.Seed;
        set
        {
            if (value && SelectedBoard != MarketBoardType.Seed)
            {
                IsAssistantTab = false;
                SelectedBoard = MarketBoardType.Seed;
            }
        }
    }

    public bool IsAuthenticated => AuthState == MarketAuthState.Authenticated;
    public bool IsAuthRequired => AuthState is MarketAuthState.MissingCookie or MarketAuthState.Expired;
    public bool IsAssistantViewVisible => IsAuthenticated && IsAssistantTab;
    public bool IsBoardControlsVisible => IsAuthenticated && !IsAssistantTab;
    public bool IsEmptyState => IsAuthenticated && !IsAssistantTab && !IsLoading && !IsScanning && Listings.Count == 0;
    public bool HasListings => IsAuthenticated && !IsAssistantTab && Listings.Count > 0;
    public bool HasTopThree => IsAuthenticated && !IsAssistantTab && TopThreeListings.Count > 0;
    public bool HasMyCrops => MyCrops.Count > 0;
    public bool IsMockProvider => _marketService is MockMarketDataService;

    public string AuthTitle => AuthState == MarketAuthState.Expired ? "米游社登录态已过期" : "连接好星友市集";
    public string AuthHint => AuthState == MarketAuthState.Expired
        ? "点击下方按钮扫码重新登录，Cookie 将自动保存至 data 目录"
        : "点击下方按钮扫码登录米游社，Cookie 将自动保存至 data 目录";
    public string ScanProgressText => $"已扫描 {ScanCompletedBatches}/{ScanTotalBatches} 批";

    public StarfriendMarketPageViewModel(
        IMarketDataService marketService,
        IMihoyoQrLoginLauncher? qrLoginLauncher = null,
        MarketImageCacheService? imageCacheService = null,
        MarketBestPriceCacheStore? bestPriceCache = null,
        IConfigService? configService = null)
    {
        _marketService = marketService;
        _qrLoginLauncher = qrLoginLauncher;
        _imageCacheService = imageCacheService;
        _bestPriceCache = bestPriceCache;
        _configService = configService;

        if (_configService is not null)
        {
            _suppressConfigPersist = true;
            ShareWithVisitCode = _configService.Config.Market.ShareWithVisitCode;
            AutoShareDaily = _configService.Config.Market.AutoShareDaily;
            _suppressConfigPersist = false;
        }

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) => UpdateCountdownDisplay();
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        _countdownTimer.Start();
        await RefreshHomeAndBoardInternalAsync(allowQrLoginPrompt: false);
    }

    [RelayCommand]
    private async Task OpenLoginDialogAsync()
    {
        if (IsLoading || _qrLoginLauncher is null || IsMockProvider) return;

        bool loggedIn = await _qrLoginLauncher.ShowQrLoginDialogAsync();
        if (loggedIn)
        {
            await RefreshHomeAndBoardInternalAsync(allowQrLoginPrompt: false);
        }
    }

    [RelayCommand]
    private Task RefreshHomeAndBoardAsync()
    {
        return RefreshHomeAndBoardInternalAsync(allowQrLoginPrompt: true);
    }

    private async Task RefreshHomeAndBoardInternalAsync(bool allowQrLoginPrompt)
    {
        if (IsLoading) return;
        IsLoading = true;
        StatusMessage = string.Empty;
        bool shouldPromptQrLogin = false;

        try
        {
            var home = await _marketService.GetHomeStatusAsync();
            AuthState = home.AuthState;

            if (home.Player is not null)
            {
                string cleanPlayerName = MarketNicknameFormatter.StripColorTags(home.Player.Nickname);
                PlayerSummary = $"{cleanPlayerName} · {home.Player.RegionName}";
                PlayerTooltip = string.IsNullOrWhiteSpace(home.Player.Uid)
                    ? cleanPlayerName
                    : $"{cleanPlayerName} · UID {home.Player.Uid}";
                PlayerInitial = string.IsNullOrWhiteSpace(cleanPlayerName) ? "星" : cleanPlayerName[..1];
                MyVisitCode = home.Player.VisitCode ?? string.Empty;
                PlayerAvatar = _imageCacheService?.TryGetCached(home.Player.AvatarUrl);
                if (_imageCacheService is not null && !string.IsNullOrWhiteSpace(home.Player.AvatarUrl))
                {
                    _ = LoadPlayerAvatarAsync(home.Player.AvatarUrl);
                }
            }
            else
            {
                ResetPlayerState();
            }

            ApplyMyCrops(home.MyCrops);

            var countdown = SelectedBoard == MarketBoardType.Crop ? home.CropCountdown : home.SeedCountdown;
            _activeRefreshEndUnix = countdown?.RefreshEndUnix ?? 0;
            UpdateCountdownDisplay();

            if (AuthState != MarketAuthState.Authenticated)
            {
                Listings.Clear();
                TopThreeListings.Clear();
                StatusMessage = home.ErrorMessage ?? "未配置登录态";
                shouldPromptQrLogin = allowQrLoginPrompt
                    && _qrLoginLauncher is not null
                    && !IsMockProvider
                    && AuthState is MarketAuthState.MissingCookie or MarketAuthState.Expired;
            }
            else
            {
                await LoadFiltersAsync();
                await LoadBatchAsync();
                await TryAutoShareForCurrentSlotAsync();
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
            NotifyStateFlags();
        }

        if (shouldPromptQrLogin && _qrLoginLauncher is not null)
        {
            bool loggedIn = await _qrLoginLauncher.ShowQrLoginDialogAsync();
            if (loggedIn)
            {
                await RefreshHomeAndBoardInternalAsync(allowQrLoginPrompt: false);
            }
        }
    }

    [RelayCommand]
    private async Task LoadBatchAsync()
    {
        if (!IsAuthenticated) return;
        IsLoading = true;
        try
        {
            int filterId = SelectedFilter?.ItemId ?? 0;
            var batch = await _marketService.GetMarketListAsync(SelectedBoard, filterId);

            if (SyncAuthStateFromService(batch.ErrorMessage))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(batch.ErrorMessage))
            {
                StatusMessage = $"刷新失败：{batch.ErrorMessage}";
                return;
            }

            if (batch.RefreshEndUnix > 0)
            {
                _activeRefreshEndUnix = batch.RefreshEndUnix;
                UpdateCountdownDisplay();
            }

            var sorted = batch.Entries
                .Where(e => !e.IsStalePeriod)
                .OrderByDescending(e => e.Price)
                .ThenByDescending(e => !string.IsNullOrWhiteSpace(e.VisitCode))
                .ToList();

            ApplyListings(sorted);
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            StatusMessage = $"刷新失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
            NotifyStateFlags();
        }
    }

    [RelayCommand]
    private async Task ScanTopPricesAsync()
    {
        if (!IsAuthenticated || IsScanning) return;

        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        ScanCompletedBatches = 0;
        StatusMessage = "正在扫描最高收购价...";
        NotifyStateFlags();

        try
        {
            int filterId = SelectedFilter?.ItemId ?? 0;
            var progress = new Progress<int>(completed =>
            {
                ScanCompletedBatches = completed;
                OnPropertyChanged(nameof(ScanProgressText));
            });

            var ranked = await _marketService.ScanTopPricesAsync(
                SelectedBoard,
                filterId,
                ScanTotalBatches,
                progress,
                _scanCts.Token);

            if (SyncAuthStateFromService(_marketService.LastErrorMessage))
            {
                return;
            }

            string? scanError = _marketService.LastErrorMessage;
            if (ranked.Count > 0)
            {
                ApplyListings(ranked);
                StatusMessage = string.IsNullOrWhiteSpace(scanError)
                    ? string.Empty
                    : $"扫描中途中断（已保留已扫结果）：{scanError}";
            }
            else if (!string.IsNullOrWhiteSpace(scanError))
            {
                StatusMessage = $"扫描失败：{scanError}";
            }
            else
            {
                ApplyListings(ranked);
                StatusMessage = string.Empty;
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已停止扫描";
        }
        catch (Exception ex)
        {
            StatusMessage = $"扫描异常：{ex.Message}";
        }
        finally
        {
            IsScanning = false;
            NotifyStateFlags();
        }
    }

    [RelayCommand]
    private void StopScan()
    {
        _scanCts?.Cancel();
    }

    [RelayCommand]
    private async Task CopyVisitCodeAsync(MarketListingCardItem? item)
    {
        if (item is null || !item.HasVisitCode) return;

        if (!TryCopyToClipboard(item.VisitCode))
        {
            StatusMessage = "剪贴板访问失败，请重试";
            return;
        }

        foreach (var entry in Listings)
        {
            entry.IsCopied = ReferenceEquals(entry, item);
        }
        await Task.Delay(1600);
        item.IsCopied = false;
    }

    [RelayCommand]
    private async Task CopyUidAsync(MarketListingCardItem? item)
    {
        if (item is null || !item.HasUid) return;

        if (!TryCopyToClipboard(item.PublisherUid))
        {
            StatusMessage = "剪贴板访问失败，请重试";
            return;
        }

        foreach (var entry in Listings)
        {
            entry.IsUidCopied = ReferenceEquals(entry, item);
        }
        await Task.Delay(1600);
        item.IsUidCopied = false;
    }

    [RelayCommand]
    private async Task CopyTopCardAsync(MarketListingCardItem? item)
    {
        if (item is null) return;

        string target = item.HasVisitCode ? item.VisitCode : item.PublisherUid;
        if (string.IsNullOrWhiteSpace(target)) return;

        if (!TryCopyToClipboard(target))
        {
            return;
        }

        item.IsCopied = true;
        await Task.Delay(1200);
        item.IsCopied = false;
    }

    internal static bool TryCopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                // copy: false avoids OleFlushClipboard race errors with Windows Clipboard History
                Clipboard.SetDataObject(text, false);
                return true;
            }
            catch
            {
                try
                {
                    Clipboard.SetText(text);
                    return true;
                }
                catch
                {
                    Thread.Sleep(25 * (attempt + 1));
                }
            }
        }

        try
        {
            if (Clipboard.ContainsText() && string.Equals(Clipboard.GetText(), text, StringComparison.Ordinal))
            {
                return true;
            }
        }
        catch
        {
            // ignore
        }

        return false;
    }

    [RelayCommand]
    private async Task ToggleMockAuthStateAsync()
    {
        if (_marketService is not MockMarketDataService mock) return;

        var next = AuthState == MarketAuthState.Authenticated
            ? MarketAuthState.MissingCookie
            : MarketAuthState.Authenticated;
        mock.SetSimulatedAuthState(next);
        await RefreshHomeAndBoardInternalAsync(allowQrLoginPrompt: false);
    }

    [RelayCommand]
    private async Task ShareMyMarketAsync()
    {
        if (!IsAuthenticated || IsSharing) return;

        IsSharing = true;
        ShareStatusMessage = "正在分享今日菜市...";
        try
        {
            var outcome = await _marketService.PublishMyMarketAsync(MarketBoardType.Crop, ShareWithVisitCode);
            if (SyncAuthStateFromService(outcome.Message))
            {
                ShareStatusMessage = string.Empty;
                return;
            }

            ShareStatusMessage = outcome.Message ?? (outcome.Success ? "已成功分享今日菜市" : "分享失败，请稍后重试");
            if (outcome.Success && _configService is not null && _activeRefreshEndUnix > 0)
            {
                _configService.Config.Market.LastAutoShareRefreshEndUnix = _activeRefreshEndUnix;
                _configService.Save();
            }
        }
        catch (Exception ex)
        {
            ShareStatusMessage = $"分享失败：{ex.Message}";
        }
        finally
        {
            IsSharing = false;
        }
    }

    private async Task TryAutoShareForCurrentSlotAsync()
    {
        if (!IsAuthenticated || !AutoShareDaily || IsSharing || _activeRefreshEndUnix <= 0)
        {
            return;
        }

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (nowUnix >= _activeRefreshEndUnix)
        {
            return;
        }

        long lastSharedSlot = _configService?.Config.Market.LastAutoShareRefreshEndUnix ?? 0;
        if (lastSharedSlot == _activeRefreshEndUnix)
        {
            return;
        }

        IsSharing = true;
        try
        {
            var outcome = await _marketService.PublishMyMarketAsync(MarketBoardType.Crop, ShareWithVisitCode);
            if (SyncAuthStateFromService(outcome.Message))
            {
                return;
            }

            if (outcome.Success)
            {
                if (_configService is not null)
                {
                    _configService.Config.Market.LastAutoShareRefreshEndUnix = _activeRefreshEndUnix;
                    _configService.Save();
                }

                ShareStatusMessage = "已自动分享本时段今日菜市";
            }
            else if (!string.IsNullOrWhiteSpace(outcome.Message))
            {
                ShareStatusMessage = $"自动分享提示：{outcome.Message}";
            }
        }
        catch (Exception ex)
        {
            ShareStatusMessage = $"自动分享异常：{ex.Message}";
        }
        finally
        {
            IsSharing = false;
        }
    }

    partial void OnShareWithVisitCodeChanged(bool value)
    {
        if (_suppressConfigPersist || _configService is null) return;
        _configService.Config.Market.ShareWithVisitCode = value;
        _configService.Save();
    }

    partial void OnAutoShareDailyChanged(bool value)
    {
        if (!_suppressConfigPersist && _configService is not null)
        {
            _configService.Config.Market.AutoShareDaily = value;
            _configService.Save();
        }

        if (value && _initialized && IsAuthenticated)
        {
            _ = TryAutoShareForCurrentSlotAsync();
        }
    }

    partial void OnIsAssistantTabChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCropBoard));
        OnPropertyChanged(nameof(IsSeedBoard));
        NotifyStateFlags();
    }

    partial void OnPlayerAvatarChanged(BitmapImage? value)
    {
        OnPropertyChanged(nameof(HasPlayerAvatar));
    }

    partial void OnMyVisitCodeChanged(string value)
    {
        OnPropertyChanged(nameof(HasMyVisitCode));
    }

    partial void OnShareStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasShareStatus));
    }

    partial void OnStatusMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatusMessage));
        OnPropertyChanged(nameof(IsStatusBannerVisible));
    }

    partial void OnIsScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStatusBannerVisible));
    }

    private void ResetPlayerState()
    {
        PlayerSummary = "未连接账号";
        PlayerTooltip = string.Empty;
        PlayerInitial = "星";
        MyVisitCode = string.Empty;
        PlayerAvatar = null;
    }

    private bool SyncAuthStateFromService(string? errorMessage = null)
    {
        var serviceAuthState = _marketService.AuthState;
        if (serviceAuthState is not (MarketAuthState.Expired or MarketAuthState.MissingCookie))
        {
            return false;
        }

        AuthState = serviceAuthState;
        ResetPlayerState();
        Listings.Clear();
        TopThreeListings.Clear();
        MyCrops.Clear();

        string? resolvedError = !string.IsNullOrWhiteSpace(errorMessage)
            ? errorMessage
            : _marketService.LastErrorMessage;
        StatusMessage = !string.IsNullOrWhiteSpace(resolvedError)
            ? resolvedError
            : (serviceAuthState == MarketAuthState.Expired
                ? "米游社登录态已过期，请重新扫码登录"
                : "未配置登录态");

        NotifyStateFlags();
        return true;
    }

    partial void OnSelectedBoardChanged(MarketBoardType value)
    {
        OnPropertyChanged(nameof(IsCropBoard));
        OnPropertyChanged(nameof(IsSeedBoard));
        if (_initialized)
        {
            _ = RefreshHomeAndBoardInternalAsync(allowQrLoginPrompt: false);
        }
    }

    partial void OnSelectedFilterChanged(MarketFilterOption? value)
    {
        if (_initialized && IsAuthenticated && !IsLoading)
        {
            _ = LoadBatchAsync();
        }
    }

    partial void OnAuthStateChanged(MarketAuthState value)
    {
        NotifyStateFlags();
    }

    private async Task LoadFiltersAsync()
    {
        int prevId = SelectedFilter?.ItemId ?? 0;
        var options = await _marketService.GetFilterOptionsAsync(SelectedBoard);

        FilterOptions.Clear();
        FilterOptions.Add(new MarketFilterOption(0, SelectedBoard == MarketBoardType.Crop ? "全部作物" : "全部种子"));
        foreach (var opt in options)
        {
            FilterOptions.Add(opt);
        }

        SelectedFilter = FilterOptions.FirstOrDefault(x => x.ItemId == prevId) ?? FilterOptions[0];
    }

    private void ApplyListings(IReadOnlyList<MarketListing> entries)
    {
        Listings.Clear();
        TopThreeListings.Clear();

        var allCards = new List<MarketListingCardItem>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var card = new MarketListingCardItem
            {
                PublishId = e.PublishId,
                ItemId = e.ItemId,
                Rank = i + 1,
                ItemName = string.IsNullOrWhiteSpace(e.ItemName) ? "未知作物" : e.ItemName,
                ItemIconUrl = e.ItemIconUrl,
                ItemIcon = _imageCacheService?.TryGetCached(e.ItemIconUrl),
                Price = e.Price,
                PublisherUid = e.PublisherUid,
                PublisherNickname = string.IsNullOrWhiteSpace(e.PublisherNickname)
                    ? "星友"
                    : MarketNicknameFormatter.StripColorTags(e.PublisherNickname),
                VisitCode = e.VisitCode
            };
            allCards.Add(card);
            Listings.Add(card);
        }

        // 合并并持久化本时段（RefreshEndUnix）各作物最高价，换一批时不会让已刷出的最高价回落；跨时段/过期自动作废
        var slotBestEntries = _bestPriceCache?.MergeAndSave(SelectedBoard, _activeRefreshEndUnix, entries)
            ?? Array.Empty<MarketListing>();

        // Top 3：当筛选“全部作物”时优先使用本时段累计的各作物最高价（小麦/水稻/辣椒），不足 3 项再按当前批高价补齐
        int activeFilterId = SelectedFilter?.ItemId ?? 0;
        var topCards = new List<MarketListingCardItem>(3);
        if (activeFilterId == 0)
        {
            foreach (var best in slotBestEntries)
            {
                topCards.Add(CreateCardItem(best, topCards.Count + 1));
                if (topCards.Count >= 3) break;
            }

            var seenItemIds = new HashSet<int>(topCards.Select(c => c.ItemId));
            foreach (var card in allCards)
            {
                if (topCards.Count >= 3) break;
                if (card.ItemId > 0 && seenItemIds.Add(card.ItemId))
                {
                    topCards.Add(card);
                }
            }
        }
        else
        {
            var cachedForFilter = slotBestEntries.FirstOrDefault(e => e.ItemId == activeFilterId);
            if (cachedForFilter is not null)
            {
                var topBatchFirst = allCards.FirstOrDefault();
                if (topBatchFirst is null || cachedForFilter.Price > topBatchFirst.Price)
                {
                    topCards.Add(CreateCardItem(cachedForFilter, 1));
                }
            }
        }

        foreach (var card in allCards)
        {
            if (topCards.Count >= 3) break;
            if (!topCards.Any(t => t.PublishId == card.PublishId && t.PublisherUid == card.PublisherUid && t.ItemId == card.ItemId))
            {
                topCards.Add(card);
            }
        }

        for (int i = 0; i < topCards.Count; i++)
        {
            var src = topCards[i];
            TopThreeListings.Add(new MarketListingCardItem
            {
                PublishId = src.PublishId,
                ItemId = src.ItemId,
                Rank = i + 1,
                ItemName = src.ItemName,
                ItemIconUrl = src.ItemIconUrl,
                ItemIcon = src.ItemIcon,
                Price = src.Price,
                PublisherUid = src.PublisherUid,
                PublisherNickname = src.PublisherNickname,
                VisitCode = src.VisitCode
            });
        }

        if (_imageCacheService is not null)
        {
            _ = LoadCardIconsAsync(allCards, TopThreeListings.ToList());
        }
    }

    private MarketListingCardItem CreateCardItem(MarketListing e, int rank) =>
        new()
        {
            PublishId = e.PublishId,
            ItemId = e.ItemId,
            Rank = rank,
            ItemName = string.IsNullOrWhiteSpace(e.ItemName) ? "未知作物" : e.ItemName,
            ItemIconUrl = e.ItemIconUrl,
            ItemIcon = _imageCacheService?.TryGetCached(e.ItemIconUrl),
            Price = e.Price,
            PublisherUid = e.PublisherUid,
            PublisherNickname = string.IsNullOrWhiteSpace(e.PublisherNickname)
                ? "星友"
                : MarketNicknameFormatter.StripColorTags(e.PublisherNickname),
            VisitCode = e.VisitCode
        };

    private async Task LoadCardIconsAsync(
        IReadOnlyList<MarketListingCardItem> listings,
        IReadOnlyList<MarketListingCardItem> topCards)
    {
        if (_imageCacheService is null) return;

        var urls = listings.Concat(topCards)
            .Select(c => c.ItemIconUrl)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string url in urls)
        {
            var bmp = await _imageCacheService.GetImageAsync(url, decodePixelWidth: 64);
            if (bmp is null) continue;

            var dispatcher = Application.Current?.Dispatcher;
            void Assign()
            {
                foreach (var c in listings)
                {
                    if (string.Equals(c.ItemIconUrl, url, StringComparison.OrdinalIgnoreCase))
                    {
                        c.ItemIcon = bmp;
                    }
                }
                foreach (var c in topCards)
                {
                    if (string.Equals(c.ItemIconUrl, url, StringComparison.OrdinalIgnoreCase))
                    {
                        c.ItemIcon = bmp;
                    }
                }
            }

            if (dispatcher is null || dispatcher.CheckAccess())
            {
                Assign();
            }
            else
            {
                await dispatcher.InvokeAsync(Assign);
            }
        }
    }

    private void UpdateCountdownDisplay()
    {
        if (_activeRefreshEndUnix <= 0)
        {
            CountdownText = "--:--:--";
            return;
        }

        long remain = Math.Max(0, _activeRefreshEndUnix - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var ts = TimeSpan.FromSeconds(remain);
        CountdownText = $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void ApplyMyCrops(IReadOnlyList<MarketMyCropItem>? crops)
    {
        MyCrops.Clear();
        if (crops is null || crops.Count == 0)
        {
            OnPropertyChanged(nameof(HasMyCrops));
            return;
        }

        var cards = new List<MarketMyCropCardItem>(crops.Count);
        foreach (var c in crops)
        {
            var item = new MarketMyCropCardItem
            {
                ItemId = c.ItemId,
                Name = string.IsNullOrWhiteSpace(c.Name) ? "未知作物" : c.Name,
                IconUrl = c.IconUrl,
                Icon = _imageCacheService?.TryGetCached(c.IconUrl),
                Price = c.Price
            };
            cards.Add(item);
            MyCrops.Add(item);
        }

        OnPropertyChanged(nameof(HasMyCrops));
        if (_imageCacheService is not null)
        {
            _ = LoadMyCropIconsAsync(cards);
        }
    }

    private async Task LoadMyCropIconsAsync(IReadOnlyList<MarketMyCropCardItem> cards)
    {
        if (_imageCacheService is null) return;

        foreach (var card in cards)
        {
            if (string.IsNullOrWhiteSpace(card.IconUrl)) continue;
            var bmp = await _imageCacheService.GetImageAsync(card.IconUrl, decodePixelWidth: 64);
            if (bmp is null) continue;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                card.Icon = bmp;
            }
            else
            {
                await dispatcher.InvokeAsync(() => card.Icon = bmp);
            }
        }
    }

    private async Task LoadPlayerAvatarAsync(string avatarUrl)
    {
        if (_imageCacheService is null) return;
        var bmp = await _imageCacheService.GetImageAsync(avatarUrl, decodePixelWidth: 72);
        if (bmp is null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            PlayerAvatar = bmp;
        }
        else
        {
            await dispatcher.InvokeAsync(() => PlayerAvatar = bmp);
        }
    }

    [RelayCommand]
    private void OpenOfficialMarketWeb()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://act.mihoyo.com/planet/event/e20261204market-r3pqf8/index.html?game_biz=hyg_cn&mhy_presentation_style=fullscreen&mhy_auth_required=true",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignored
        }
    }

    private void NotifyStateFlags()
    {
        OnPropertyChanged(nameof(IsAuthenticated));
        OnPropertyChanged(nameof(IsAuthRequired));
        OnPropertyChanged(nameof(IsAssistantViewVisible));
        OnPropertyChanged(nameof(IsBoardControlsVisible));
        OnPropertyChanged(nameof(IsEmptyState));
        OnPropertyChanged(nameof(HasListings));
        OnPropertyChanged(nameof(HasTopThree));
        OnPropertyChanged(nameof(HasMyCrops));
        OnPropertyChanged(nameof(AuthTitle));
        OnPropertyChanged(nameof(AuthHint));
        OnPropertyChanged(nameof(ScanProgressText));
    }
}
