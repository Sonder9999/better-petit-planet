using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using BetterPetitPlanet.Core.DataSources.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

public sealed partial class GametaRichWikiService
{
    public async Task<GametaCollectionDetail?> GetCollectionDetailAsync(
        string kind,
        string slug,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return null;

        string normalizedKind = NormalizeCollectionKind(kind);
        string safeSlug = SanitizeSlug(slug);
        if (string.IsNullOrWhiteSpace(safeSlug))
            return null;

        // 材料页在 Gameta 站内没有独立子路由，所有详情字段已在 materials.json 目录中完整提供
        if (normalizedKind == GametaCollectionKinds.Materials)
        {
            return await BuildMaterialDetailAsync(safeSlug, forceRefresh, ct).ConfigureAwait(false);
        }

        string cacheFile = $"collection_detail_{normalizedKind}_{safeSlug}.json";
        var cached = await TryReadCacheAsync<GametaCollectionDetail>(cacheFile, ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && !string.IsNullOrWhiteSpace(cached.Name))
        {
            return cached with { FromCache = true };
        }

        var keyLock = CollectionKeyLocks.GetOrAdd($"{CollectionCacheScopeKey}:detail:{normalizedKind}:{safeSlug}", static _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recheck = await TryReadCacheAsync<GametaCollectionDetail>(cacheFile, ct).ConfigureAwait(false);
            if (!forceRefresh && recheck is not null && !string.IsNullOrWhiteSpace(recheck.Name))
            {
                return recheck with { FromCache = true };
            }

            try
            {
                string pageURL = $"{BaseUrl}{LocaleBase}/{normalizedKind}/{safeSlug}/";
                string payloadURL = $"{pageURL}_payload.json";
                string payloadJson = await FetchWithRateLimitAsync(payloadURL, ct).ConfigureAwait(false);

                var detail = await Task.Run(() =>
                {
                    var root = NuxtPayloadDecoder.Decode(payloadJson);
                    var obj = FindPrimaryDataObject(root);
                    if (obj is null) return null;
                    return ParseCollectionDetail(normalizedKind, safeSlug, obj, pageURL, DateTimeOffset.UtcNow);
                }, ct).ConfigureAwait(false);

                if (detail is not null)
                {
                    await WriteCacheAsync(cacheFile, detail, ct).ConfigureAwait(false);
                    return detail;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Gameta.CollectionDetailUnavailable Kind={Kind} Slug={Slug} ErrorType={ErrorType}",
                    normalizedKind, safeSlug, ex.GetType().Name);
            }

            if (recheck is not null) return recheck with { FromCache = true };
            if (cached is not null) return cached with { FromCache = true };
            return null;
        }
        finally
        {
            keyLock.Release();
        }
    }

    private async Task<GametaCollectionDetail?> BuildMaterialDetailAsync(string slug, bool forceRefresh, CancellationToken ct)
    {
        var catalog = await GetCollectionCatalogAsync(GametaCollectionKinds.Materials, forceRefresh, ct).ConfigureAwait(false);
        var item = catalog.Items.FirstOrDefault(i => i.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return null;

        var facts = new List<GametaCollectionFact>();
        if (!string.IsNullOrWhiteSpace(item.GroupName))
            facts.Add(new("分类", item.GroupName));
        if (!string.IsNullOrWhiteSpace(item.AcquireWay))
            facts.Add(new("获取方式", item.AcquireWay));
        if (!string.IsNullOrWhiteSpace(item.PriceText))
            facts.Add(new("售价", $"{item.PriceText} 碎钱", item.PriceIconURL));
        if (item.EmbeddedCraftables is { Count: > 0 } craftables)
            facts.Add(new("可制作家具", $"{craftables.Count} 件"));

        return new GametaCollectionDetail(
            Kind: GametaCollectionKinds.Materials,
            Slug: item.Slug,
            Name: item.Name,
            IconURL: item.IconURL,
            BgURL: string.Empty,
            QualityTag: item.QualityTag,
            QualityLabel: "材料",
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: item.GroupName,
            Quote: string.Empty,
            Leads: string.IsNullOrWhiteSpace(item.SearchKeywords) ? [] : [item.SearchKeywords],
            CodexText: item.SearchKeywords,
            RadiantText: string.Empty,
            Seasons: [],
            TimeLabel: string.Empty,
            TimeIconURL: string.Empty,
            NeighborWearable: false,
            Facts: facts,
            Seed: null,
            CropHarvests: [],
            CropCrowns: [],
            FlowerVariants: [],
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: [],
            Tasks: [],
            OutfitPieces: [],
            RelatedItems: item.EmbeddedCraftables ?? [],
            SourcePageURL: $"{BaseUrl}{LocaleBase}/materials/#{item.Slug}",
            UpdatedAt: catalog.UpdatedAt,
            FromCache: catalog.FromCache);
    }

    private GametaCollectionDetail ParseCollectionDetail(
        string kind,
        string slug,
        JsonObject obj,
        string pageURL,
        DateTimeOffset now) => kind switch
        {
            GametaCollectionKinds.Fish or GametaCollectionKinds.Bugs or GametaCollectionKinds.ShoreCreatures =>
                ParseCreatureDetail(kind, slug, obj, pageURL, now),
            GametaCollectionKinds.Crops => ParseCropDetail(slug, obj, pageURL, now),
            GametaCollectionKinds.Flowers => ParseFlowerDetail(slug, obj, pageURL, now),
            GametaCollectionKinds.Trees => ParseTreeDetail(slug, obj, pageURL, now),
            GametaCollectionKinds.Furniture => ParseFurnitureDetail(slug, obj, pageURL, now),
            GametaCollectionKinds.Clothes => ParseClothesDetail(slug, obj, pageURL, now),
            GametaCollectionKinds.Outfits => ParseOutfitDetail(slug, obj, pageURL, now),
            _ => ParseGenericDetail(kind, slug, obj, pageURL, now)
        };

    private GametaCollectionDetail ParseCreatureDetail(string kind, string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        string name = Str(obj, "name") ?? slug;
        string tag = NormalizeQualityTag(Str(obj, "tag"));
        int no = Int(obj, "no") ?? 0;
        string catalogNo = no > 0 ? $"#{no:D3}" : string.Empty;
        string timeLabel = Str(obj, "time") ?? string.Empty;

        var facts = ParseFactList(obj["facts"] as JsonArray);
        var tasks = ParseStringArray(obj["tasks"] as JsonArray);
        var related = new List<GametaCollectionRelatedItem>();
        if (obj["more"] is JsonArray moreArr)
        {
            foreach (var mo in moreArr.OfType<JsonObject>())
            {
                string mslug = Str(mo, "slug") ?? string.Empty;
                string mname = Str(mo, "name") ?? mslug;
                if (string.IsNullOrWhiteSpace(mslug)) continue;
                int mp = Int(mo, "price") ?? 0;
                related.Add(new GametaCollectionRelatedItem(
                    kind,
                    mslug,
                    mname,
                    BuildCardTileIpx(Str(mo, "icon")),
                    NormalizeQualityTag(Str(mo, "tag")),
                    Str(mo, "time") ?? string.Empty,
                    mp > 0 ? $"{mp} 碎钱" : string.Empty));
            }
        }

        string timeIcon = facts.FirstOrDefault(f => f.Label.Contains("时间", StringComparison.Ordinal))?.IconURL ?? string.Empty;

        return new GametaCollectionDetail(
            Kind: kind,
            Slug: slug,
            Name: name,
            IconURL: BuildHeroIpx(Str(obj, "icon")),
            BgURL: string.Empty,
            QualityTag: tag,
            QualityLabel: GetQualityLabel(tag),
            CatalogNo: catalogNo,
            ScientificName: Str(obj, "scientific") ?? string.Empty,
            GroupName: Str(obj, "zone") ?? GametaCollectionKinds.GetDisplayName(kind),
            Quote: Str(obj, "quote") ?? string.Empty,
            Leads: ParseStringArray(obj["lead"] as JsonArray),
            CodexText: Str(obj, "codex") ?? string.Empty,
            RadiantText: StripGameRichTags(Str(obj, "radiant")),
            Seasons: ParseSeasonFlags(obj["sea"] as JsonArray),
            TimeLabel: timeLabel,
            TimeIconURL: timeIcon,
            NeighborWearable: false,
            Facts: facts,
            Seed: null,
            CropHarvests: [],
            CropCrowns: [],
            FlowerVariants: [],
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: [],
            Tasks: tasks,
            OutfitPieces: [],
            RelatedItems: related,
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }

    private GametaCollectionDetail ParseGenericDetail(string kind, string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        return new GametaCollectionDetail(
            Kind: kind,
            Slug: slug,
            Name: Str(obj, "name") ?? slug,
            IconURL: BuildHeroIpx(Str(obj, "icon") ?? Str(obj, "pic")),
            BgURL: string.Empty,
            QualityTag: NormalizeQualityTag(Str(obj, "tag")),
            QualityLabel: GetQualityLabel(NormalizeQualityTag(Str(obj, "tag"))),
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: GametaCollectionKinds.GetDisplayName(kind),
            Quote: Str(obj, "quote") ?? string.Empty,
            Leads: ParseStringArray(obj["lead"] as JsonArray),
            CodexText: Str(obj, "codex") ?? Str(obj, "text") ?? string.Empty,
            RadiantText: string.Empty,
            Seasons: [],
            TimeLabel: string.Empty,
            TimeIconURL: string.Empty,
            NeighborWearable: false,
            Facts: ParseFactList(obj["facts"] as JsonArray),
            Seed: null,
            CropHarvests: [],
            CropCrowns: [],
            FlowerVariants: [],
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: [],
            Tasks: [],
            OutfitPieces: [],
            RelatedItems: [],
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }

    private List<GametaCollectionFact> ParseFactList(JsonArray? arr)
    {
        var list = new List<GametaCollectionFact>();
        if (arr is null) return list;

        foreach (var fo in arr.OfType<JsonObject>())
        {
            string label = Str(fo, "label") ?? string.Empty;
            string val = Str(fo, "v") ?? string.Empty;
            string coin = Str(fo, "coin") ?? string.Empty;
            string icon = BuildSmallIpx(Str(fo, "icon"));
            if (!string.IsNullOrWhiteSpace(coin) && !string.IsNullOrWhiteSpace(val))
            {
                val = $"{val} {coin}";
                if (string.IsNullOrEmpty(icon))
                    icon = BuildSmallIpx(DefaultDoughPath);
            }
            if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(val))
                list.Add(new GametaCollectionFact(label, val, icon));
        }

        return list;
    }

    private List<GametaCollectionPieceItem> ParseClothesPieces(JsonArray? arr)
    {
        var pieces = new List<GametaCollectionPieceItem>();
        if (arr is null) return pieces;

        foreach (var po in arr.OfType<JsonObject>())
        {
            string pslug = Str(po, "slug") ?? string.Empty;
            string pname = Str(po, "name") ?? pslug;
            if (string.IsNullOrWhiteSpace(pname)) continue;

            string ptag = NormalizeQualityTag(Str(po, "tag"));
            string pq = Str(po, "q") ?? GetQualityLabel(ptag);
            string slot = Str(po, "tab") ?? string.Empty;
            string style = Str(po, "style") ?? string.Empty;
            string src = string.Empty;
            string price = string.Empty;
            string priceIcon = string.Empty;
            if (po["where"] is JsonObject wo)
            {
                src = Str(wo, "text") ?? string.Empty;
                price = Str(wo, "price") ?? string.Empty;
                priceIcon = BuildSmallIpx(Str(wo, "coin"));
            }

            pieces.Add(new GametaCollectionPieceItem(
                GametaCollectionKinds.Clothes,
                pslug,
                pname,
                BuildClothesTileIpx(Str(po, "pic")),
                ptag,
                pq,
                slot,
                style,
                src,
                price,
                priceIcon));
        }

        return pieces;
    }

    private static List<string> ParseStringArray(JsonArray? arr)
    {
        var list = new List<string>();
        if (arr is null) return list;
        foreach (var item in arr)
        {
            string s = item?.ToString()?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(s))
                list.Add(s);
        }
        return list;
    }

    private static (int Min, int Max) ParseMarketRange(JsonArray? arr)
    {
        if (arr is null || arr.Count < 2) return (0, 0);
        return (IntVal(arr[0]) ?? 0, IntVal(arr[1]) ?? 0);
    }

    private static List<GametaCollectionColorDot> ParseColorDots(JsonArray? arr)
    {
        var list = new List<GametaCollectionColorDot>();
        if (arr is null) return list;
        foreach (var co in arr.OfType<JsonObject>())
        {
            string cname = Str(co, "name") ?? string.Empty;
            string hex = Str(co, "dot") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(cname))
                list.Add(new GametaCollectionColorDot(cname, hex));
        }
        return list;
    }
}
