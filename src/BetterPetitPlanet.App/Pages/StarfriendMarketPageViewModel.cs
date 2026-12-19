using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Mihoyo;
using Microsoft.Extensions.DependencyInjection;
using QRCoder;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class StarfriendMarketPageViewModel(UILocalization text, AppLifetime lifetime,
    IServiceScopeFactory scopes, IConfigService config, MarketBestPriceCacheStore prices, TimeProvider clock)
    : PageViewModel(text, lifetime)
{
    private CancellationTokenSource? _login;
    private CancellationToken _visitToken;
    private long _slotEnd;
    [ObservableProperty] private bool _isAssistantTab;
    [ObservableProperty] private int _scanCompletedBatches;
    public const int ScanTotalBatches = 5;
    [ObservableProperty] private IReadOnlyList<CropRow> _myCrops = [];

    [ObservableProperty] private MarketBoardType _board;
    [ObservableProperty] private MarketAuthState _authState;
    [ObservableProperty] private MarketPlayerInfo? _player;
    [ObservableProperty] private bool _showLogin;
    [ObservableProperty] private BitmapSource? _QRCode;
    [ObservableProperty] private MihoyoQRLoginState _QRState;
    [ObservableProperty] private IReadOnlyList<MarketFilterOption> _filters = [];
    [ObservableProperty] private MarketFilterOption? _selectedFilter;
    [ObservableProperty] private bool _includeVisitCode;
    [ObservableProperty] private IReadOnlyList<MarketListing> _listings = [];
    [ObservableProperty] private IReadOnlyList<MarketListing> _bestPrices = [];

    public bool IsAuthenticated => AuthState == MarketAuthState.Authenticated;
    public bool IsAuthRequired => !IsAuthenticated;
    public bool IsAssistantViewVisible => IsAuthenticated && IsAssistantTab;
    public bool IsCropBoard => !IsAssistantTab && Board == MarketBoardType.Crop;
    public bool IsSeedBoard => !IsAssistantTab && Board == MarketBoardType.Seed;
    public bool IsBoardControlsVisible => IsAuthenticated && !IsAssistantTab;
    public bool HasListings => IsBoardControlsVisible && (Listings.Count > 0 || BestPrices.Count > 0);
    public bool HasTopThree => BestPrices.Count > 0;
    public bool IsEmptyState => IsBoardControlsVisible && !HasListings;
    public bool HasMyCrops => MyCrops.Count > 0;
    public bool HasMyVisitCode => !string.IsNullOrWhiteSpace(Player?.VisitCode);
    public bool HasPlayerAvatar => !string.IsNullOrWhiteSpace(Player?.AvatarURL);
    public string PlayerTooltip => Player?.Nickname ?? "";
    public string PlayerInitial => PlayerTooltip.Length > 0 ? PlayerTooltip[..1] : "";
    public string AuthText => Text.Get($"UI.Market.Auth.{AuthState}");
    public string AuthHint => Text.Get("UI.Market.AuthHint");
    public string QRText => Text.Get($"UI.Market.QR.{QRState}");
    public bool IsStatusBannerVisible => StatusMessage.Length > 0;
    public IReadOnlyList<ListingRow> TopThreeListings => BestPrices.Take(3).Select((entry, index) => new ListingRow(entry, index + 1)).ToArray();
    public IReadOnlyList<ListingRow> ListingRows => Listings.Select(entry => new ListingRow(entry,
        TopRank(entry.PublishId))).ToArray();
    public string SlotText
    {
        get
        {
            long remaining = _slotEnd - clock.GetUtcNow().ToUnixTimeSeconds();
            return remaining > 0 ? TimeSpan.FromSeconds(remaining).ToString(@"hh\:mm\:ss") : "";
        }
    }

    private int TopRank(string id)
    {
        for (int i = 0; i < Math.Min(3, BestPrices.Count); i++)
            if (BestPrices[i].PublishId == id)
                return i + 1;
        return 0;
    }

    public bool OnlyVisitCodes
    {
        get => config.Config.Market.OnlyWithVisitCode;
        set
        {
            if (value == OnlyVisitCodes)
                return;
            TryChange(() => config.Update(current => current with
            {
                Market = current.Market with { OnlyWithVisitCode = value }
            }));
            OnPropertyChanged();
            _ = RefreshAsync(_visitToken);
        }
    }

    partial void OnAuthStateChanged(MarketAuthState value)
    {
        OnPropertiesChanged(nameof(AuthText), nameof(IsAuthenticated), nameof(IsAuthRequired));
        NotifyTabs();
    }

    partial void OnIsAssistantTabChanged(bool value) => NotifyTabs();
    partial void OnMyCropsChanged(IReadOnlyList<CropRow> value) => OnPropertyChanged(nameof(HasMyCrops));
    partial void OnPlayerChanged(MarketPlayerInfo? value) =>
        OnPropertiesChanged(nameof(HasMyVisitCode), nameof(HasPlayerAvatar), nameof(PlayerTooltip), nameof(PlayerInitial));

    partial void OnListingsChanged(IReadOnlyList<MarketListing> value) => NotifyListings();
    partial void OnBestPricesChanged(IReadOnlyList<MarketListing> value) => NotifyListings();

    private void NotifyListings() =>
        OnPropertiesChanged(nameof(HasListings), nameof(HasTopThree), nameof(IsEmptyState), nameof(ListingRows), nameof(TopThreeListings));

    private void NotifyTabs()
    {
        OnPropertiesChanged(nameof(IsCropBoard), nameof(IsSeedBoard), nameof(IsBoardControlsVisible), nameof(IsAssistantViewVisible));
        NotifyListings();
    }

    [RelayCommand]
    private void SelectTab(string tab)
    {
        if (string.Equals(tab, "seed", StringComparison.OrdinalIgnoreCase))
            return;

        IsAssistantTab = string.Equals(tab, "assistant", StringComparison.OrdinalIgnoreCase);
        Board = MarketBoardType.Crop;
    }

    [RelayCommand]
    private void CopyUID(ListingRow? row) => CopyText(row?.Source.PublisherUid);

    [RelayCommand]
    private void CopyVisitCode(ListingRow? row) => CopyText(row?.Source.VisitCode);

    [RelayCommand]
    private void CopyTopCard(ListingRow? row) => CopyText(row?.HasVisitCode == true ? row.Source.VisitCode : row?.Source.PublisherUid);

    private void CopyText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        try { Clipboard.SetText(value); }
        catch (ExternalException error) { ReportFailure("UI.Error.Operation", error); }
    }

    partial void OnQRStateChanged(MihoyoQRLoginState value) => OnPropertyChanged(nameof(QRText));
    partial void OnBoardChanged(MarketBoardType value)
    {
        Listings = [];
        BestPrices = [];
        NotifyTabs();
        _ = RefreshAsync(_visitToken);
    }

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        _visitToken = token;
        await RefreshAsync(token);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (await timer.WaitForNextTickAsync(token))
            OnPropertyChanged(nameof(SlotText));
    }

    protected override void OnLeave()
    {
        _visitToken = new CancellationToken(canceled: true);
        CloseLogin();
    }

    [RelayCommand]
    private Task RefreshAsync(CancellationToken token) => WithMarketAsync(RefreshMarketAsync, token);

    private async Task RefreshMarketAsync(IMarketDataService market, CancellationToken stop)
    {
        var home = await market.GetHomeStatusAsync(stop);
        stop.ThrowIfCancellationRequested();
        AuthState = home.AuthState;
        Player = IsAuthenticated ? home.Player : null;
        MyCrops = (home.MyCrops ?? []).Select(crop => new CropRow(crop)).ToArray();
        if (!IsAuthenticated)
        {
            ResetListings();
            return;
        }

        var board = Board;
        _slotEnd = (board == MarketBoardType.Crop ? home.CropCountdown : home.SeedCountdown)?.RefreshEndUnix ?? 0;
        var filters = await market.GetFilterOptionsAsync(board, stop);
        stop.ThrowIfCancellationRequested();
        int filter = SelectedFilter?.ItemId ?? 0;
        Filters = filters;
        SelectedFilter = Filters.FirstOrDefault(option => option.ItemId == filter);
        BestPrices = prices.LoadValidBest(board, _slotEnd);
        await ReadListingsAsync(market, stop);
    }

    [RelayCommand]
    private Task NextBatchAsync(CancellationToken token) => WithMarketAsync(ReadListingsAsync, token);

    private async Task ReadListingsAsync(IMarketDataService market, CancellationToken token)
    {
        var batch = await market.GetMarketListAsync(Board, SelectedFilter?.ItemId ?? 0, token);
        token.ThrowIfCancellationRequested();
        AuthState = market.AuthState;
        if (!IsAuthenticated)
        {
            ResetListings();
            return;
        }
        if (batch.ErrorMessage is not null)
        {
            SetStatus("UI.Market.RequestFailed");
            return;
        }

        Listings = batch.Entries;
        if (batch.RefreshEndUnix > 0)
            _slotEnd = batch.RefreshEndUnix;
        BestPrices = prices.MergeAndSave(Board, _slotEnd, batch.Entries).Take(12).ToArray();
        OnPropertyChanged(nameof(SlotText));
    }

    [RelayCommand]
    private Task ScanPricesAsync(CancellationToken token) => WithMarketAsync(async (market, stop) =>
    {
        ScanCompletedBatches = 0;
        var progress = new Progress<int>(count => ScanCompletedBatches = count);
        var found = await market.ScanTopPricesAsync(Board, SelectedFilter?.ItemId ?? 0, ScanTotalBatches, progress, stop);
        stop.ThrowIfCancellationRequested();
        AuthState = market.AuthState;
        if (!IsAuthenticated)
        {
            ResetListings();
            return;
        }
        BestPrices = prices.MergeAndSave(Board, _slotEnd, found).Take(12).ToArray();
        SetStatus("UI.Market.ScanComplete");
    }, token);

    [RelayCommand]
    private void CancelScan() => ScanPricesCommand.Cancel();

    [RelayCommand]
    private Task PublishAsync(CancellationToken token) => WithMarketAsync(async (market, stop) =>
    {
        var result = await market.PublishMyMarketAsync(Board, IncludeVisitCode, stop);
        SetStatus(result.Success ? "UI.Market.Published" : "UI.Market.RequestFailed");
    }, token);

    private Task WithMarketAsync(Func<IMarketDataService, CancellationToken, Task> action, CancellationToken token) =>
        RunAsync(async stop =>
        {
            stop.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<IMarketDataService>(), stop);
        }, "UI.Market.RequestFailed", token);

    [RelayCommand]
    private Task OpenLoginAsync(CancellationToken token) => RunAsync(async stop =>
    {
        using var login = CancellationTokenSource.CreateLinkedTokenSource(stop, _visitToken);
        _login = login;
        ShowLogin = true;
        QRState = MihoyoQRLoginState.Created;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<IMihoyoQRLoginService>();
            using var session = await service.CreateSessionAsync(login.Token);
            login.Token.ThrowIfCancellationRequested();
            QRCode = RenderQR(session.QRURL);
            while (!login.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), clock, login.Token);
                var result = await service.PollStatusAsync(session, login.Token);
                login.Token.ThrowIfCancellationRequested();
                QRState = result.State;
                if (result.State == MihoyoQRLoginState.Confirmed)
                {
                    var completed = await service.CompleteLoginAsync(session, login.Token);
                    login.Token.ThrowIfCancellationRequested();
                    SetStatus(completed.Success ? "UI.Market.LoginComplete" : "UI.Market.LoginFailed");
                    if (completed.Success)
                    {
                        await RefreshMarketAsync(scope.ServiceProvider.GetRequiredService<IMarketDataService>(), login.Token);
                    }
                    break;
                }
                if (result.State is MihoyoQRLoginState.Expired or MihoyoQRLoginState.Error)
                {
                    SetStatus($"UI.Market.QR.{result.State}");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (login.IsCancellationRequested) { }
        finally
        {
            _login = null;
            QRCode = null;
            ShowLogin = false;
        }
    }, "UI.Market.LoginFailed", token);

    [RelayCommand]
    private void CloseLogin()
    {
        _login?.Cancel();
        QRCode = null;
        ShowLogin = false;
    }

    private static BitmapSource RenderQR(string URL)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(URL, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        using var image = new MemoryStream(qr.GetGraphic(5));
        var result = BitmapFrame.Create(image, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        result.Freeze();
        return result;
    }

    private void ResetListings()
    {
        _slotEnd = 0;
        Player = null;
        MyCrops = [];
        Listings = [];
        BestPrices = [];
        Filters = [];
        SelectedFilter = null;
        OnPropertyChanged(nameof(SlotText));
    }

    public sealed record ListingRow(MarketListing Source, int Rank)
    {
        public string ItemIconURL => Source.ItemIconURL;
        public string ItemName => Source.ItemName;
        public string PublisherNickname => Source.PublisherNickname;
        public int Price => Source.Price;
        public bool HasItemIcon => !string.IsNullOrWhiteSpace(ItemIconURL);
        public bool HasVisitCode => !string.IsNullOrWhiteSpace(Source.VisitCode);
        public bool HasUID => !string.IsNullOrWhiteSpace(Source.PublisherUid);
        public bool IsTopThree => Rank > 0;
        public string RankBadge => $"TOP {Rank}";
    }

    public sealed record CropRow(MarketMyCropItem Source)
    {
        public string Name => Source.Name;
        public int Price => Source.Price;
        public string IconURL => Source.IconURL;
        public bool HasIcon => !string.IsNullOrWhiteSpace(IconURL);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(StatusMessage))
            OnPropertyChanged(nameof(IsStatusBannerVisible));
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(AuthText), nameof(AuthHint), nameof(QRText), nameof(SlotText));
    }
}
