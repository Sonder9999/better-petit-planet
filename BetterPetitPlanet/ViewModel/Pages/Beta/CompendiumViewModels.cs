using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.ViewModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BetterPetitPlanet.Core.DataSources.Contracts;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed partial class CollectionDomainTabViewModel : ObservableObject
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string DefaultKind { get; init; }
    public required IReadOnlyList<string> Kinds { get; init; }

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class CollectionSubTabViewModel : ObservableObject
{
    public required string Kind { get; init; }
    public required string DomainKey { get; init; }
    public required string Label { get; init; }

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _collectedCount;

    [ObservableProperty]
    private bool _isSelected;

    public string DisplayCount => TotalCount > 0 ? TotalCount.ToString() : string.Empty;
    public bool HasCount => TotalCount > 0;
    public string ProgressTooltip => TotalCount > 0
        ? $"{Label}：已获得 {CollectedCount} / {TotalCount}"
        : Label;

    partial void OnTotalCountChanged(int value)
    {
        OnPropertyChanged(nameof(DisplayCount));
        OnPropertyChanged(nameof(HasCount));
        OnPropertyChanged(nameof(ProgressTooltip));
    }

    partial void OnCollectedCountChanged(int value) => OnPropertyChanged(nameof(ProgressTooltip));
}

public sealed record CollectionFilterOptionViewModel(
    string Key,
    string Label,
    int Count)
{
    public string DisplayText => Count > 0 ? $"{Label} ({Count})" : Label;
    public override string ToString() => DisplayText;
}

public sealed partial class CollectionItemCardViewModel : ObservableObject
{
    public GametaCollectionSummaryItem Entry { get; }

    public string Kind => Entry.Kind;
    public string Slug => Entry.Slug;
    public string Name => Entry.Name;
    public string CollectKey => Entry.Name;
    public string GroupKey => Entry.GroupKey;
    public string GroupName => Entry.GroupName;
    public string GroupIconURL => Entry.GroupIconURL;
    public string IconURL => Entry.IconURL;
    public string DetailBgURL => Entry.DetailBgURL;
    public string QualityTag => Entry.QualityTag;
    public string QualityLabel => Entry.QualityLabel;
    public string CatalogNo => Entry.CatalogNo;
    public string Subtitle => Entry.Subtitle;
    public string SecondaryBadge => Entry.SecondaryBadge;
    public string PriceText => Entry.PriceText;
    public string PriceIconURL => Entry.PriceIconURL;
    public string TimeLabel => Entry.TimeLabel;
    public string TimeIconURL => Entry.TimeIconURL;
    public string ColorDotHex => Entry.ColorDotHex;
    public bool NeighborWearable => Entry.NeighborWearable;

    public bool IsCreature => GametaCollectionKinds.IsCreature(Kind);
    public bool IsOutfit => Kind == GametaCollectionKinds.Outfits;
    public bool HasCatalogNo => !string.IsNullOrWhiteSpace(CatalogNo);
    public bool HasColorDot => !string.IsNullOrWhiteSpace(ColorDotHex);
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle) && !IsCreature;
    public bool HasPrice => !string.IsNullOrWhiteSpace(PriceText);
    public bool HasPriceIcon => !string.IsNullOrWhiteSpace(PriceIconURL);
    public bool HasTimeIcon => !string.IsNullOrWhiteSpace(TimeIconURL);
    public bool HasSecondaryBadge => !string.IsNullOrWhiteSpace(SecondaryBadge) && !IsCreature && Kind != GametaCollectionKinds.Crops;

    public bool HasSeasons => Entry.Seasons is { Length: 4 };
    public bool SpringOn => Entry.Seasons is { Length: 4 } && Entry.Seasons[0];
    public bool SummerOn => Entry.Seasons is { Length: 4 } && Entry.Seasons[1];
    public bool AutumnOn => Entry.Seasons is { Length: 4 } && Entry.Seasons[2];
    public bool WinterOn => Entry.Seasons is { Length: 4 } && Entry.Seasons[3];

    public string CardTooltip => string.IsNullOrWhiteSpace(Subtitle)
        ? $"{Name}（点击查看详情）"
        : $"{Name} · {Subtitle}（点击查看详情）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CollectedStatusLabel))]
    [NotifyPropertyChangedFor(nameof(CardOpacity))]
    private bool _isCollected;

    public string CollectedStatusLabel => IsCollected ? "已获得" : "未获得";
    public double CardOpacity => IsCollected ? 0.78 : 1.0;

    public CollectionItemCardViewModel(GametaCollectionSummaryItem entry, bool isCollected)
    {
        Entry = entry;
        _isCollected = isCollected;
    }
}

public sealed class CollectionSectionViewModel
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string IconURL { get; init; }
    public required int TotalInGroup { get; init; }
    public required int CollectedInGroup { get; init; }
    public required IReadOnlyList<CollectionItemCardViewModel> Items { get; init; }

    public bool HasIcon => !string.IsNullOrWhiteSpace(IconURL);
    public string ProgressBadge => $"{CollectedInGroup}/{TotalInGroup}";
}

public sealed partial class CollectionFlowerVariantViewModel : ObservableObject
{
    public GametaFlowerVariantRow Row { get; }
    public string Name => Row.Name;
    public string IconURL => Row.IconURL;
    public string QualityTag => Row.QualityTag;
    public string SellLabel => Row.SellLabel;
    public string DyeNeedLabel => Row.DyeNeedLabel;
    public IReadOnlyList<GametaCollectionColorDot> DyeColors => Row.DyeColors;
    public IReadOnlyList<GametaCollectionRelatedItem> CrownCrops => Row.CrownCrops;
    public bool HasCrownCrops => Row.HasCrownCrops;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    private bool _isCollected;

    public string StatusLabel => IsCollected ? "已获得" : "标记获得";

    public CollectionFlowerVariantViewModel(GametaFlowerVariantRow row, bool isCollected)
    {
        Row = row;
        _isCollected = isCollected;
    }
}

public sealed partial class CollectionPieceViewModel : ObservableObject
{
    public GametaCollectionPieceItem Piece { get; }
    public string Kind => Piece.Kind;
    public string Slug => Piece.Slug;
    public string Name => Piece.Name;
    public string IconURL => Piece.IconURL;
    public string QualityTag => Piece.QualityTag;
    public string MetaLine => Piece.MetaLine;
    public string PriceSummary => Piece.PriceSummary;
    public string PriceIconURL => Piece.PriceIconURL;
    public bool HasPriceIcon => !string.IsNullOrWhiteSpace(PriceIconURL);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    private bool _isCollected;

    public string StatusLabel => IsCollected ? "已获得" : "标记获得";

    public CollectionPieceViewModel(GametaCollectionPieceItem piece, bool isCollected)
    {
        Piece = piece;
        _isCollected = isCollected;
    }
}
