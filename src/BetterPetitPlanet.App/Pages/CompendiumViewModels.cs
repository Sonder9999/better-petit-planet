using System;
using System.Collections.Generic;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class CollectionDomainTabViewModel : ObservableObject
{
    public required string Key { get; init; }
    [ObservableProperty]
    private string _label = string.Empty;
    public required string DefaultKind { get; init; }
    public required IReadOnlyList<string> Kinds { get; init; }

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class CollectionSubTabViewModel : ObservableObject
{
    public required string Kind { get; init; }
    public required string DomainKey { get; init; }
    public required UILocalization Text { get; init; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressTooltip))]
    private string _label = string.Empty;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _collectedCount;

    [ObservableProperty]
    private bool _isSelected;

    public string DisplayCount => TotalCount > 0 ? TotalCount.ToString() : string.Empty;
    public bool HasCount => TotalCount > 0;
    public string ProgressTooltip => TotalCount > 0
        ? Text.Get("UI.Compendium.TabProgress", ("label", Label), ("collected", CollectedCount), ("total", TotalCount))
        : Label;

    partial void OnTotalCountChanged(int value)
    {
        OnPropertyChanged(nameof(DisplayCount));
        OnPropertyChanged(nameof(HasCount));
        OnPropertyChanged(nameof(ProgressTooltip));
    }

    partial void OnCollectedCountChanged(int value) => RefreshText();

    internal void RefreshText() => OnPropertyChanged(nameof(ProgressTooltip));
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
    private readonly UILocalization _text;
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
    public string QualityLabel => CollectionText.Quality(_text, Entry.QualityTag, Entry.QualityLabel);
    public string CatalogNo => Entry.CatalogNo;
    public string Subtitle
    {
        get
        {
            if (Entry.OutfitPieceCount > 0)
                return _text.Get("Wiki.Collection.OutfitPieces", ("quality", QualityLabel), ("count", Entry.OutfitPieceCount));
            if (!string.IsNullOrEmpty(Entry.QualityLabel) && Entry.Subtitle.StartsWith(Entry.QualityLabel, StringComparison.Ordinal) &&
                (Entry.Subtitle.Length == Entry.QualityLabel.Length ||
                    Entry.Subtitle.AsSpan(Entry.QualityLabel.Length).StartsWith(" · ", StringComparison.Ordinal)))
                return QualityLabel + Entry.Subtitle[Entry.QualityLabel.Length..];
            return Entry.Subtitle;
        }
    }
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

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(QualityLabel));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(CardTooltip));
        OnPropertyChanged(nameof(CollectedStatusLabel));
    }

    public string CardTooltip => string.IsNullOrWhiteSpace(Subtitle)
        ? _text.Get("UI.Compendium.CardHint", ("name", Name))
        : _text.Get("UI.Compendium.CardSubtitleHint", ("name", Name), ("subtitle", Subtitle));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CollectedStatusLabel))]
    [NotifyPropertyChangedFor(nameof(CardOpacity))]
    private bool _isCollected;

    public string CollectedStatusLabel => IsCollected ? _text.Get("UI.Compendium.Collected") : _text.Get("UI.Compendium.Uncollected");
    public double CardOpacity => IsCollected ? 0.78 : 1.0;

    public CollectionItemCardViewModel(GametaCollectionSummaryItem entry, bool isCollected, UILocalization text)
    {
        Entry = entry;
        _text = text;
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
    private readonly UILocalization _text;
    public GametaFlowerVariantRow Row { get; }
    public string Name => Row.Name;
    public string IconURL => Row.IconURL;
    public string QualityTag => Row.QualityTag;
    public string SellLabel => CollectionText.Sell(_text, Row.SellPrice);
    public string DyeNeedLabel => Row.DyeNeedCount > 0
        ? _text.Get("Wiki.Collection.DyeNeed", ("count", Row.DyeNeedCount))
        : _text.Get("Wiki.Collection.NoDye");

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(SellLabel));
        OnPropertyChanged(nameof(DyeNeedLabel));
        OnPropertyChanged(nameof(StatusLabel));
    }
    public IReadOnlyList<GametaCollectionColorDot> DyeColors => Row.DyeColors;
    public IReadOnlyList<GametaCollectionRelatedItem> CrownCrops => Row.CrownCrops;
    public bool HasCrownCrops => Row.HasCrownCrops;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    private bool _isCollected;

    public string StatusLabel => IsCollected ? _text.Get("UI.Compendium.Collected") : _text.Get("UI.Compendium.MarkObtained");

    public CollectionFlowerVariantViewModel(GametaFlowerVariantRow row, bool isCollected, UILocalization text)
    {
        Row = row;
        _text = text;
        _isCollected = isCollected;
    }
}

public sealed partial class CollectionPieceViewModel : ObservableObject
{
    private readonly UILocalization _text;
    public GametaCollectionPieceItem Piece { get; }
    public string Kind => Piece.Kind;
    public string Slug => Piece.Slug;
    public string Name => Piece.Name;
    public string IconURL => Piece.IconURL;
    public string QualityTag => Piece.QualityTag;
    public string MetaLine
    {
        get
        {
            string quality = CollectionText.Quality(_text, Piece.QualityTag, Piece.QualityLabel);
            return (string.IsNullOrWhiteSpace(Piece.StyleText)
                ? $"{quality} · {Piece.SlotName}"
                : $"{quality} · {Piece.SlotName} · {Piece.StyleText}").Trim(' ', '·');
        }
    }

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(MetaLine));
        OnPropertyChanged(nameof(StatusLabel));
    }
    public string PriceSummary => Piece.PriceSummary;
    public string PriceIconURL => Piece.PriceIconURL;
    public bool HasPriceIcon => !string.IsNullOrWhiteSpace(PriceIconURL);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    private bool _isCollected;

    public string StatusLabel => IsCollected ? _text.Get("UI.Compendium.Collected") : _text.Get("UI.Compendium.MarkObtained");

    public CollectionPieceViewModel(GametaCollectionPieceItem piece, bool isCollected, UILocalization text)
    {
        Piece = piece;
        _text = text;
        _isCollected = isCollected;
    }
}

internal static class CollectionText
{
    public static string Resolve(UILocalization text, string? value)
    {
        if (value is null)
            return string.Empty;
        return value.StartsWith("Wiki.Collection.", StringComparison.Ordinal) ||
            value.StartsWith("UI.Wiki.Category.", StringComparison.Ordinal)
                ? text.Get(value) : value;
    }

    public static string Quality(UILocalization text, string tag, string? label)
    {
        string key = $"Wiki.Collection.Quality.{tag}";
        return label is not null && text.MatchesDefault(key, label) ? text.Get(key) : Resolve(text, label);
    }

    public static string Sell(UILocalization text, int price) => text.Get("Wiki.Collection.Sell", ("price", price));

    public static string MarketRange(UILocalization text, int min, int max) => max > 0
        ? text.Get("Wiki.Collection.MarketRange", ("min", min), ("max", max))
        : string.Empty;
}

public sealed class CollectionCropHarvestViewModel(GametaCropHarvestTier row, UILocalization text)
{
    public string Name => row.Name;
    public string IconURL => row.IconURL;
    public string QualityTag => row.QualityTag;
    public bool HasMarketRange => row.HasMarketRange;
    public string SellLabel => CollectionText.Sell(text, row.SellPrice);
    public string MarketRangeLabel => CollectionText.MarketRange(text, row.MarketMin, row.MarketMax);
}

public sealed class CollectionCropCrownViewModel(GametaCropCrownVariant row, UILocalization text)
{
    public string Name => row.Name;
    public string IconURL => row.IconURL;
    public string QualityTag => row.QualityTag;
    public IReadOnlyList<GametaCollectionColorDot> Colors => row.Colors;
    public IReadOnlyList<GametaCollectionRelatedItem> ExampleFlowers => row.ExampleFlowers;
    public string SellLabel => CollectionText.Sell(text, row.SellPrice);
    public string MarketRangeLabel => CollectionText.MarketRange(text, row.MarketMin, row.MarketMax);
    public string NeedLabel => row.NeedCount > 0
        ? text.Get("Wiki.Collection.NearbyFlowers", ("count", row.NeedCount))
        : string.Empty;
}
