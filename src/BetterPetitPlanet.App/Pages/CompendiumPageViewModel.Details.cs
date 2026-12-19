using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class CompendiumPageViewModel
{
    // ========== 详情页状态 ==========

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDetail))]
    [NotifyPropertyChangedFor(nameof(IsDetailVisible))]
    [NotifyPropertyChangedFor(nameof(IsListVisible))]
    [NotifyPropertyChangedFor(nameof(DetailBreadcrumb))]
    [NotifyPropertyChangedFor(nameof(DetailQuality))]
    [NotifyPropertyChangedFor(nameof(DetailGroup))]
    [NotifyPropertyChangedFor(nameof(DetailFacts))]
    [NotifyPropertyChangedFor(nameof(DetailCropHarvests))]
    [NotifyPropertyChangedFor(nameof(DetailCropCrowns))]
    [NotifyPropertyChangedFor(nameof(DetailCodexTitle))]
    [NotifyPropertyChangedFor(nameof(DetailRelatedTitle))]
    private GametaCollectionDetail? _selectedDetail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetailVisible))]
    [NotifyPropertyChangedFor(nameof(IsListVisible))]
    private bool _isDetailLoading;

    private LocalizedMessage _detailStatus;

    public string DetailStatusText => _text.Get(_detailStatus);

    private void SetDetailStatus(string key, params (string Name, object? Value)[] values) =>
        SetProperty(ref _detailStatus, new LocalizedMessage(key, values), nameof(DetailStatusText));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailCollectedButtonText))]
    private bool _isSelectedDetailCollected;

    [ObservableProperty]
    private bool _canGoBackDetail;

    public bool HasSelectedDetail => SelectedDetail is not null;
    public bool IsDetailVisible => SelectedDetail is not null || IsDetailLoading;
    public bool IsListVisible => !IsDetailVisible;
    public string DetailCollectedButtonText => IsSelectedDetailCollected ? _text.Get("UI.Compendium.CollectedChecked") : _text.Get("UI.Compendium.MarkCollected");
    public string DetailBreadcrumb => SelectedDetail is null
        ? _text.Get("UI.Page.Collections")
        : _text.Get("Wiki.Collection.Breadcrumb", ("kind", GetKindTitle(SelectedDetail.Kind)), ("name", SelectedDetail.Name));

    [RelayCommand]
    private void ToggleFlowerVariantCollected(CollectionFlowerVariantViewModel? variant)
    {
        if (variant is null) return;
        _unlockStore.SetItemCollected(variant.Name, !variant.IsCollected);
    }

    [RelayCommand]
    private void TogglePieceCollected(CollectionPieceViewModel? piece)
    {
        if (piece is null) return;
        _unlockStore.SetItemCollected(piece.Name, !piece.IsCollected);
    }

    [RelayCommand]
    private void ToggleSelectedDetailCollected()
    {
        if (SelectedDetail is null) return;
        string key = string.IsNullOrWhiteSpace(_selectedDetailHighlightName)
            ? SelectedDetail.Name
            : _selectedDetailHighlightName;
        _unlockStore.SetItemCollected(key, !IsSelectedDetailCollected);
    }

    // ========== 详情页交互 ==========

    [RelayCommand]
    private async Task OpenDetailAsync(CollectionItemCardViewModel? card)
    {
        if (card is null || string.IsNullOrWhiteSpace(card.Slug)) return;
        _detailHistory.Clear();
        CanGoBackDetail = false;
        await LoadDetailInternalAsync(card.Kind, card.Slug, card.Name, forceRefresh: false);
    }

    [RelayCommand]
    private async Task OpenRelatedDetailAsync(GametaCollectionRelatedItem? related)
    {
        if (related is null || string.IsNullOrWhiteSpace(related.Slug)) return;
        if (SelectedDetail is not null)
        {
            _detailHistory.Push((SelectedDetail.Kind, SelectedDetail.Slug, _selectedDetailHighlightName));
            CanGoBackDetail = _detailHistory.Count > 0;
        }
        await LoadDetailInternalAsync(related.Kind, related.Slug, related.Name, forceRefresh: false);
    }

    [RelayCommand]
    private async Task OpenPieceDetailAsync(CollectionPieceViewModel? piece)
    {
        if (piece is null || string.IsNullOrWhiteSpace(piece.Slug)) return;
        if (SelectedDetail is not null)
        {
            _detailHistory.Push((SelectedDetail.Kind, SelectedDetail.Slug, _selectedDetailHighlightName));
            CanGoBackDetail = _detailHistory.Count > 0;
        }
        await LoadDetailInternalAsync(piece.Kind, piece.Slug, piece.Name, forceRefresh: false);
    }

    [RelayCommand]
    private async Task GoBackDetailAsync()
    {
        if (_detailHistory.Count == 0)
        {
            CloseDetail();
            return;
        }

        var prev = _detailHistory.Pop();
        CanGoBackDetail = _detailHistory.Count > 0;
        await LoadDetailInternalAsync(prev.Kind, prev.Slug, prev.HighlightName, forceRefresh: false);
    }

    [RelayCommand]
    private void CloseDetail()
    {
        CloseDetailInternal();
    }

    [RelayCommand]
    private async Task RefreshDetailAsync()
    {
        if (SelectedDetail is null) return;
        await LoadDetailInternalAsync(SelectedDetail.Kind, SelectedDetail.Slug, _selectedDetailHighlightName, forceRefresh: true);
    }

    [RelayCommand]
    private void OpenSourcePage()
    {
        if (!string.IsNullOrWhiteSpace(SelectedDetail?.SourcePageURL))
            ShellLinks.OpenURL(SelectedDetail.SourcePageURL);
    }

    [RelayCommand]
    private void NavigateToPage(string? pageKey)
    {
        if (!string.IsNullOrWhiteSpace(pageKey))
            _navigateAction?.Invoke(pageKey);
    }

    private void CloseDetailInternal()
    {
        _detailLoadCts?.Cancel();
        _detailLoadCts?.Dispose();
        _detailLoadCts = null;
        _detailHistory.Clear();
        CanGoBackDetail = false;
        IsDetailLoading = false;
        SelectedDetail = null;
        DetailFlowerVariants.Clear();
        DetailOutfitPieces.Clear();
    }

    private async Task LoadDetailInternalAsync(string kind, string slug, string highlightName, bool forceRefresh)
    {
        _detailLoadCts?.Cancel();
        _detailLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _detailLoadCts = cts;
        var ct = cts.Token;

        _selectedDetailHighlightName = highlightName;
        IsDetailLoading = true;
        SetDetailStatus("UI.Compendium.LoadingDetails");

        try
        {
            var detail = await _wikiService.GetCollectionDetailAsync(kind, slug, forceRefresh, ct);
            if (ct.IsCancellationRequested) return;

            if (detail is null)
            {
                SetDetailStatus("UI.Compendium.NoDetails");
                return;
            }

            SelectedDetail = detail;
            string collectKey = string.IsNullOrWhiteSpace(highlightName) ? detail.Name : highlightName;
            IsSelectedDetailCollected = _unlockStore.IsItemCollected(collectKey);
            SetDetailStatus(detail.FromCache ? "UI.Wiki.SyncSummary.Cached" : "UI.Wiki.SyncSummary.Synced",
                ("time", detail.UpdatedAt.ToLocalTime().ToString("HH:mm", _text.Culture)));

            DetailFlowerVariants.Clear();
            foreach (var row in detail.FlowerVariants)
                DetailFlowerVariants.Add(new CollectionFlowerVariantViewModel(row, _unlockStore.IsItemCollected(row.Name), _text));

            DetailOutfitPieces.Clear();
            foreach (var piece in detail.OutfitPieces)
                DetailOutfitPieces.Add(new CollectionPieceViewModel(piece, _unlockStore.IsItemCollected(piece.Name), _text));

            ScrollToTopRequested?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                SetDetailStatus("UI.Compendium.DetailLoadFailed", ("message", ex.Message));
        }
        finally
        {
            if (ReferenceEquals(_detailLoadCts, cts))
                IsDetailLoading = false;
        }
    }
}
