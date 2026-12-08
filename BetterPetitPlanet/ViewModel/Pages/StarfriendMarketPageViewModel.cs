using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using BetterPetitPlanet.Core.DataSources.Mocks;
using BetterPetitPlanet.Core.Market;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages;

public sealed partial class MarketListingCardItem : ObservableObject
{
    public string PublishId { get; init; } = string.Empty;
    public int Rank { get; init; }
    public bool IsTopThree => Rank is >= 1 and <= 3;
    public string RankBadge => Rank is >= 1 and <= 3 ? $"TOP {Rank}" : $"#{Rank}";
    public string ItemName { get; init; } = string.Empty;
    public string ItemGlyph => string.IsNullOrEmpty(ItemName) ? "市" : ItemName[..1];
    public string ItemIconUrl { get; init; } = string.Empty;
    public int Price { get; init; }
    public string PriceText => $"{Price}";
    public string PublisherNickname { get; init; } = string.Empty;
    public string PublisherUidTail { get; init; } = string.Empty;
    public string PublisherSummary => string.IsNullOrEmpty(PublisherUidTail)
        ? $"岛主 {PublisherNickname}"
        : $"岛主 {PublisherNickname} · {PublisherUidTail}";
    public string VisitCode { get; init; } = string.Empty;
    public bool HasVisitCode => !string.IsNullOrWhiteSpace(VisitCode);
    public string VisitCodeDisplay => HasVisitCode ? $"星空码 {VisitCode}" : "未公开星空码";

    [ObservableProperty]
    private bool _isCopied;

    public string CopyButtonText => IsCopied ? "已复制" : "复制星空码";

    partial void OnIsCopiedChanged(bool value)
    {
        OnPropertyChanged(nameof(CopyButtonText));
    }
}

public partial class StarfriendMarketPageViewModel : ObservableObject
{
    private readonly IMarketDataService _marketService;
    private readonly IMihoyoQrLoginLauncher? _qrLoginLauncher;
    private readonly DispatcherTimer _countdownTimer;
    private CancellationTokenSource? _scanCts;
    private long _activeRefreshEndUnix;
    private bool _initialized;

    public ObservableCollection<MarketFilterOption> FilterOptions { get; } = [];
    public ObservableCollection<MarketListingCardItem> Listings { get; } = [];
    public ObservableCollection<MarketListingCardItem> TopThreeListings { get; } = [];

    [ObservableProperty]
    private MarketBoardType _selectedBoard = MarketBoardType.Crop;

    [ObservableProperty]
    private MarketFilterOption? _selectedFilter;

    [ObservableProperty]
    private MarketAuthState _authState = MarketAuthState.Unknown;

    [ObservableProperty]
    private string _playerSummary = "未连接账号";

    [ObservableProperty]
    private string _countdownText = "--:--:--";

    [ObservableProperty]
    private string _statusMessage = "准备就绪";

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
        get => SelectedBoard == MarketBoardType.Crop;
        set
        {
            if (value && SelectedBoard != MarketBoardType.Crop)
            {
                SelectedBoard = MarketBoardType.Crop;
            }
        }
    }

    public bool IsSeedBoard
    {
        get => SelectedBoard == MarketBoardType.Seed;
        set
        {
            if (value && SelectedBoard != MarketBoardType.Seed)
            {
                SelectedBoard = MarketBoardType.Seed;
            }
        }
    }

    public bool IsAuthenticated => AuthState == MarketAuthState.Authenticated;
    public bool IsAuthRequired => AuthState is MarketAuthState.MissingCookie or MarketAuthState.Expired;
    public bool IsEmptyState => IsAuthenticated && !IsLoading && !IsScanning && Listings.Count == 0;
    public bool HasListings => IsAuthenticated && Listings.Count > 0;
    public bool HasTopThree => IsAuthenticated && TopThreeListings.Count > 0;
    public bool IsMockProvider => _marketService is MockMarketDataService;

    public string AuthTitle => AuthState == MarketAuthState.Expired ? "米游社登录态已过期" : "连接好星友市集";
    public string AuthHint => AuthState == MarketAuthState.Expired
        ? "点击下方按钮扫码重新登录，Cookie 将自动保存至 data 目录"
        : "点击下方按钮扫码登录米游社，Cookie 将自动保存至 data 目录";
    public string ScanProgressText => $"已扫描 {ScanCompletedBatches}/{ScanTotalBatches} 批";

    public StarfriendMarketPageViewModel(
        IMarketDataService marketService,
        IMihoyoQrLoginLauncher? qrLoginLauncher = null)
    {
        _marketService = marketService;
        _qrLoginLauncher = qrLoginLauncher;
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
        StatusMessage = "同步市集状态...";
        bool shouldPromptQrLogin = false;

        try
        {
            var home = await _marketService.GetHomeStatusAsync();
            AuthState = home.AuthState;

            if (home.Player is not null)
            {
                string cleanPlayerName = MarketNicknameFormatter.StripColorTags(home.Player.Nickname);
                PlayerSummary = $"{cleanPlayerName} · {home.Player.RegionName}";
            }
            else
            {
                PlayerSummary = "未连接账号";
            }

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
            StatusMessage = sorted.Count > 0
                ? $"已载入 {sorted.Count} 条挂单"
                : "当前筛选暂无挂单";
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

            ApplyListings(ranked);
            StatusMessage = ranked.Count > 0
                ? $"扫描完成，最高 {ranked[0].Price} 星币"
                : "扫描完成，暂无有效挂单";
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
        StatusMessage = $"已复制星空码：{item.VisitCode}";
        await Task.Delay(1800);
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

        // 最后校验一次剪贴板是否实际已写入目标文本（某些安全软件/剪贴板工具会在写入后触发 COM 异常）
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
        await RefreshHomeAndBoardAsync();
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

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            string uidTail = e.PublisherUid.Length > 4 ? e.PublisherUid[^4..] : e.PublisherUid;
            var card = new MarketListingCardItem
            {
                PublishId = e.PublishId,
                Rank = i + 1,
                ItemName = string.IsNullOrWhiteSpace(e.ItemName) ? "未知作物" : e.ItemName,
                ItemIconUrl = e.ItemIconUrl,
                Price = e.Price,
                PublisherNickname = string.IsNullOrWhiteSpace(e.PublisherNickname)
                    ? "星友"
                    : MarketNicknameFormatter.StripColorTags(e.PublisherNickname),
                PublisherUidTail = uidTail,
                VisitCode = e.VisitCode
            };
            Listings.Add(card);
            if (i < 3)
            {
                TopThreeListings.Add(card);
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

    private void NotifyStateFlags()
    {
        OnPropertyChanged(nameof(IsAuthenticated));
        OnPropertyChanged(nameof(IsAuthRequired));
        OnPropertyChanged(nameof(IsEmptyState));
        OnPropertyChanged(nameof(HasListings));
        OnPropertyChanged(nameof(HasTopThree));
        OnPropertyChanged(nameof(AuthTitle));
        OnPropertyChanged(nameof(AuthHint));
        OnPropertyChanged(nameof(ScanProgressText));
    }
}
