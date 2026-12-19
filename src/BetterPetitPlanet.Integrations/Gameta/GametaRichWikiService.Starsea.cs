using System.Text.Json.Nodes;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaRichWikiService
{
    private static readonly string[] StarseaZoneSlugs =
    [
        "hexia-zone-h83",
        "taffeh-zone-t31",
        "season-of-snowfall-hexia-zone-h84"
    ];

    public async Task<GametaStarseaCatalog> GetStarseaZonesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaStarseaCatalog>("starsea_catalog.json", ct).ConfigureAwait(false);
        var rules = Rules;
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt))
        {
            return rules.ClassifyStarsea(cached with { FromCache = true });
        }

        try
        {
            var ipxMap = new Dictionary<string, string>(_globalIpxMap, StringComparer.OrdinalIgnoreCase);

            // 先拉星海地图主页面 HTML 以收集全星域站台图/地图底图的精确 IPX 映射
            string? hubHtml = await FetchStringOrNullAsync($"{BaseURL}{LocaleBase}/starsea-map/", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(hubHtml))
            {
                CollectIpxMap(hubHtml!, ipxMap);
                CollectIpxMap(hubHtml!, _globalIpxMap);
            }

            var zones = new List<GametaStarseaZone>();
            foreach (string zSlug in StarseaZoneSlugs)
            {
                var payloadTask = FetchStringWithRetryAsync($"{BaseURL}{LocaleBase}/starsea-map/{zSlug}/_payload.json", ct);
                var zHtmlTask = FetchStringOrNullAsync($"{BaseURL}{LocaleBase}/starsea-map/{zSlug}/", ct);
                await Task.WhenAll((Task)payloadTask, zHtmlTask).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(zHtmlTask.Result))
                {
                    CollectIpxMap(zHtmlTask.Result!, ipxMap);
                    CollectIpxMap(zHtmlTask.Result!, _globalIpxMap);
                }

                var root = NuxtPayloadDecoder.Decode(payloadTask.Result);
                var zObj = FindPrimaryDataObject(root);
                if (zObj is null) continue;

                double mw = 472, mh = 453;
                if (zObj["ratio"] is JsonArray ratioArr && ratioArr.Count >= 2)
                {
                    mw = DoubleVal(ratioArr[0]) ?? 472;
                    mh = DoubleVal(ratioArr[1]) ?? 453;
                }

                var encs = new List<GametaStarseaEncounter>();
                if (zObj["enc"] is JsonArray encArr)
                {
                    foreach (var eo in encArr.OfType<JsonObject>())
                    {
                        string ename = Str(eo, "name") ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(ename)) continue;
                        string excl = string.Empty;
                        if (eo["not"] is JsonArray notArr && notArr.Count > 0)
                        {
                            var parts = notArr.Select(x => x?.GetValue<string>() ?? "").Where(x => !string.IsNullOrWhiteSpace(x));
                            excl = string.Join(", ", parts);
                        }

                        encs.Add(new GametaStarseaEncounter(
                            Name: ename,
                            Slug: Str(eo, "slug") ?? string.Empty,
                            HeadURL: ResolveIpx(Str(eo, "head"), ipxMap),
                            IsletText: Str(eo, "islet") ?? string.Empty,
                            ExclusionNote: excl));
                    }
                }

                var islets = new List<GametaStarseaIslet>();
                if (zObj["islets"] is JsonArray isArr)
                {
                    foreach (var io in isArr.OfType<JsonObject>())
                    {
                        var specs = new List<GametaStarseaAssetBadge>();
                        if (io["spec"] is JsonArray spArr)
                        {
                            foreach (var s in spArr.OfType<JsonObject>())
                            {
                                string sn = Str(s, "name") ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(sn))
                                    specs.Add(new GametaStarseaAssetBadge(sn, ResolveIpx(Str(s, "icon"), ipxMap), Int(s, "r") ?? 0));
                            }
                        }

                        var creGroups = new List<GametaStarseaCreatureGroup>();
                        if (io["cre"] is JsonArray crArr)
                        {
                            foreach (var cg in crArr.OfType<JsonObject>())
                            {
                                string catName = Str(cg, "name") ?? Str(cg, "kind") ?? Str(cg, "label") ?? "Wiki.Starsea.Creatures";
                                var items = new List<GametaStarseaAssetBadge>();
                                var listNode = cg["items"] ?? cg["list"] ?? cg["rows"];
                                if (listNode is JsonArray ciArr)
                                {
                                    foreach (var ci in ciArr.OfType<JsonObject>())
                                    {
                                        string cn = Str(ci, "name") ?? string.Empty;
                                        if (!string.IsNullOrWhiteSpace(cn))
                                            items.Add(new GametaStarseaAssetBadge(cn, ResolveIpx(Str(ci, "icon"), ipxMap), Int(ci, "r") ?? 0));
                                    }
                                }
                                if (items.Count > 0)
                                    creGroups.Add(new GametaStarseaCreatureGroup(catName, items));
                            }
                        }

                        var skillGroups = new List<GametaStarseaSkillGroup>();
                        if (io["skills"] is JsonArray skArr)
                        {
                            foreach (var sg in skArr.OfType<JsonObject>())
                            {
                                string skName = Str(sg, "name") ?? Str(sg, "label") ?? Str(sg, "skill") ?? string.Empty;
                                var nList = new List<GametaStarseaSkillNeighbor>();
                                var nNode = sg["neighbors"] ?? sg["items"] ?? sg["who"] ?? sg["list"];
                                if (nNode is JsonArray snArr)
                                {
                                    foreach (var sn in snArr.OfType<JsonObject>())
                                    {
                                        string nn = Str(sn, "name") ?? string.Empty;
                                        if (!string.IsNullOrWhiteSpace(nn))
                                            nList.Add(new GametaStarseaSkillNeighbor(
                                                nn,
                                                ResolveIpx(Str(sn, "head") ?? Str(sn, "icon"), ipxMap),
                                                Str(sn, "trait") ?? Str(sn, "tag") ?? Str(sn, "level") ?? string.Empty));
                                    }
                                }
                                if (nList.Count > 0)
                                    skillGroups.Add(new GametaStarseaSkillGroup(skName, nList));
                            }
                        }

                        bool later = BoolVal(io["later"]) ?? false;
                        islets.Add(new GametaStarseaIslet(
                            Id: Int(io, "id") ?? 0,
                            Slug: Str(io, "slug") ?? string.Empty,
                            Name: Str(io, "name") ?? string.Empty,
                            Style: Str(io, "style") ?? string.Empty,
                            PinIconURL: ResolveIpx(Str(io, "pin"), ipxMap),
                            PhotoURL: ResolveIpx(Str(io, "photo"), ipxMap),
                            XPercent: DoubleVal(io["x"]) ?? 50.0,
                            YPercent: DoubleVal(io["y"]) ?? 50.0,
                            OpenTiming: later ? "Wiki.Starsea.Later" : "Wiki.Starsea.FirstTrip",
                            Specialties: specs,
                            CreatureGroups: creGroups,
                            SkillGroups: skillGroups));
                    }
                }

                zones.Add(new GametaStarseaZone(
                    Code: Str(zObj, "code") ?? zSlug,
                    Slug: zSlug,
                    Name: Str(zObj, "name") ?? zSlug,
                    ShortName: Str(zObj, "short") ?? zSlug,
                    StationImageURL: ResolveIpx(Str(zObj, "station"), ipxMap),
                    MapImageURL: ResolveIpx(Str(zObj, "map"), ipxMap),
                    MapWidth: mw,
                    MapHeight: mh,
                    Encounters: encs,
                    Islets: islets));
            }

            if (zones.Count > 0)
            {
                var catalog = new GametaStarseaCatalog(zones, _clock.GetUtcNow(), FromCache: false);
                await WriteCacheAsync("starsea_catalog.json", catalog, ct).ConfigureAwait(false);
                return rules.ClassifyStarsea(catalog);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning("Gameta.FetchUnavailable ErrorType={ErrorType}", ex.GetType().Name);
        }

        return cached is not null
            ? rules.ClassifyStarsea(cached with { FromCache = true })
            : new GametaStarseaCatalog([], _clock.GetUtcNow(), FromCache: false);
    }
}
