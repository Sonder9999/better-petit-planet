using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.ViewModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed partial class CompendiumPageViewModel
{
    // ========== 详情页状态 ==========

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDetail))]
    [NotifyPropertyChangedFor(nameof(IsDetailVisible))]
    [NotifyPropertyChangedFor(nameof(IsListVisible))]
    [NotifyPropertyChangedFor(nameof(DetailBreadcrumb))]
    private GametaCollectionDetail? _selectedDetail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetailVisible))]
    [NotifyPropertyChangedFor(nameof(IsListVisible))]
    private bool _isDetailLoading;

    [ObservableProperty]
    private string _detailStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailCollectedButtonText))]
    private bool _isSelectedDetailCollected;

    [ObservableProperty]
    private bool _canGoBackDetail;

    public bool HasSelectedDetail => SelectedDetail is not null;
    public bool IsDetailVisible => SelectedDetail is not null || IsDetailLoading;
    public bool IsListVisible => !IsDetailVisible;
    public string DetailCollectedButtonText => IsSelectedDetailCollected ? "已获得" : "标记为已获得";
    public string DetailBreadcrumb => SelectedDetail is null
        ? "万象收藏"
        : $"万象收藏 / {GametaCollectionKinds.GetDisplayName(SelectedDetail.Kind)} / {SelectedDetail.Name}";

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
        string? url = SelectedDetail?.SourcePageURL;
        if (!string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
        }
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
        DetailStatusText = "正在加载详情…";

        try
        {
            var detail = await Task.Run(() => _wikiService.GetCollectionDetailAsync(kind, slug, forceRefresh, ct), ct);
            if (ct.IsCancellationRequested) return;

            if (detail is null)
            {
                DetailStatusText = "暂未获取到该条目的详情数据，请检查网络或稍后重试。";
                return;
            }

            SelectedDetail = detail;
            string collectKey = string.IsNullOrWhiteSpace(highlightName) ? detail.Name : highlightName;
            IsSelectedDetailCollected = _unlockStore.IsItemCollected(collectKey);
            DetailStatusText = $"{(detail.FromCache ? "本地缓存" : "已同步")} · {detail.UpdatedAt.ToLocalTime():HH:mm}";

            DetailFlowerVariants.Clear();
            foreach (var row in detail.FlowerVariants)
                DetailFlowerVariants.Add(new CollectionFlowerVariantViewModel(row, _unlockStore.IsItemCollected(row.Name)));

            DetailOutfitPieces.Clear();
            foreach (var piece in detail.OutfitPieces)
                DetailOutfitPieces.Add(new CollectionPieceViewModel(piece, _unlockStore.IsItemCollected(piece.Name)));

            ScrollToTopRequested?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                DetailStatusText = $"详情加载失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_detailLoadCts, cts))
                IsDetailLoading = false;
        }
    }
}
