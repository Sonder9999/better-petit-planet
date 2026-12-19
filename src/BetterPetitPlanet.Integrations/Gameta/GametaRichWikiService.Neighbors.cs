using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaRichWikiService
{
    private static readonly Regex NeighborCardRegex = new(
        @"<a\b[^>]*href=""/petit-planet/(?:[a-z0-9-]+/)?neighbors/(?<slug>[a-z0-9-]+)/""[^>]*class=""cb""[^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public async Task<GametaNeighborsCatalog> GetNeighborsAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaNeighborsCatalog>("neighbors_catalog.json", ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt))
        {
            return cached with { FromCache = true };
        }

        try
        {
            string html = await FetchStringWithRetryAsync($"{BaseURL}{LocaleBase}/neighbors/", ct).ConfigureAwait(false);
            CollectIpxMap(html, _globalIpxMap);

            var neighbors = new List<GametaNeighborSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in NeighborCardRegex.Matches(html))
            {
                string slug = m.Groups["slug"].Value.Trim();
                if (!seen.Add(slug)) continue;

                string inner = m.Groups["inner"].Value;
                string art = ExtractImgSrcByClass(inner, "art");
                string bday = ExtractSpanByClass(inner, "chip-b");
                string name = ExtractSpanByClass(inner, "cb-name");
                string nick = ExtractSpanByClass(inner, "cb-nick");
                string planet = ExtractSpanByClass(inner, "cb-home");

                neighbors.Add(new GametaNeighborSummary(
                    Slug: slug,
                    Name: string.IsNullOrWhiteSpace(name) ? slug : name,
                    Nickname: nick,
                    Birthday: bday,
                    Planet: planet,
                    ArtURL: ToFullURL(art)));
            }

            if (neighbors.Count > 0)
            {
                var catalog = new GametaNeighborsCatalog(neighbors, _clock.GetUtcNow(), FromCache: false);
                await WriteCacheAsync("neighbors_catalog.json", catalog, ct).ConfigureAwait(false);
                return catalog;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning("Gameta.FetchUnavailable ErrorType={ErrorType}", ex.GetType().Name);
        }

        return cached is not null
            ? cached with { FromCache = true }
            : new GametaNeighborsCatalog([], _clock.GetUtcNow(), FromCache: false);
    }

    public async Task<GametaNeighborDetail?> GetNeighborDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        string safeSlug = SanitizeSlug(slug);
        string cacheFile = $"neighbor_{safeSlug}.json";

        var cached = await TryReadCacheAsync<GametaNeighborDetail>(cacheFile, ct).ConfigureAwait(false);
        // 若旧缓存缺少全量扩展字段（Keepsakes / JourneyGroups / Houses），自动重新拉取升级缓存
        if (!forceRefresh && cached is not null && cached.Keepsakes is not null && cached.JourneyGroups is not null && cached.Houses is not null)
        {
            return cached;
        }

        try
        {
            var payloadTask = FetchStringWithRetryAsync($"{BaseURL}{LocaleBase}/neighbors/{safeSlug}/_payload.json", ct);
            var htmlTask = FetchStringOrNullAsync($"{BaseURL}{LocaleBase}/neighbors/{safeSlug}/", ct);
            await Task.WhenAll((Task)payloadTask, htmlTask).ConfigureAwait(false);

            var pageIpx = new Dictionary<string, string>(_globalIpxMap, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(htmlTask.Result))
            {
                CollectIpxMap(htmlTask.Result!, pageIpx);
                CollectIpxMap(htmlTask.Result!, _globalIpxMap);
            }

            var root = NuxtPayloadDecoder.Decode(payloadTask.Result);
            var obj = FindPrimaryDataObject(root);
            if (obj is null) return cached;

            string bday = (obj["bday"] as JsonObject) is JsonObject bo
                ? (Str(bo, "short") ?? Str(bo, "long") ?? string.Empty)
                : (Str(obj, "bday") ?? string.Empty);

            var traits = new List<GametaNeighborTrait>();
            if (obj["traits"] is JsonArray tArr)
            {
                foreach (var t in tArr.OfType<JsonObject>())
                {
                    string tn = Str(t, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(tn))
                        traits.Add(new GametaNeighborTrait(tn, ResolveIpx(Str(t, "icon"), pageIpx)));
                }
            }

            var friends = new List<GametaNeighborFriend>();
            if (obj["friends"] is JsonArray fArr)
            {
                foreach (var f in fArr.OfType<JsonObject>())
                {
                    string fn = Str(f, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(fn))
                        friends.Add(new GametaNeighborFriend(
                            Str(f, "slug") ?? string.Empty,
                            fn,
                            ResolveIpx(Str(f, "head"), pageIpx)));
                }
            }

            var bonds = new List<GametaNeighborBondLevel>();
            if (obj["bond"] is JsonArray bArr)
            {
                foreach (var b in bArr.OfType<JsonObject>())
                {
                    int lv = Int(b, "level") ?? 0;
                    string task = Str(b, "task") ?? string.Empty;
                    string rTitle = string.Empty, rDesc = string.Empty, rIcon = string.Empty;
                    if (b["reward"] is JsonObject ro)
                    {
                        rTitle = Str(ro, "name") ?? Str(ro, "title") ?? string.Empty;
                        rDesc = Str(ro, "text") ?? Str(ro, "desc") ?? string.Empty;
                        rIcon = ResolveIpx(Str(ro, "icon") ?? Str(ro, "pic"), pageIpx);
                    }
                    else if (b["reward"] is JsonValue rv && rv.TryGetValue<string>(out var rs))
                    {
                        rDesc = rs;
                    }

                    bonds.Add(new GametaNeighborBondLevel(lv, task, rTitle, rDesc, rIcon));
                }
            }

            var loves = ParseNeighborItems(obj["loves"], pageIpx);
            var gifts = ParseNeighborItems(obj["gifts"], pageIpx);

            var likes = new List<GametaNeighborTag>();
            if (obj["likes"] is JsonArray lkArr)
            {
                foreach (var lk in lkArr.OfType<JsonObject>())
                {
                    string ln = Str(lk, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(ln))
                        likes.Add(new GametaNeighborTag(ln, ResolveIpx(Str(lk, "icon"), pageIpx), IsDislike: false));
                }
            }

            var dislikes = new List<GametaNeighborTag>();
            if (obj["dislikes"] is JsonArray dlArr)
            {
                foreach (var dl in dlArr.OfType<JsonObject>())
                {
                    string dn = Str(dl, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(dn))
                        dislikes.Add(new GametaNeighborTag(dn, ResolveIpx(Str(dl, "icon"), pageIpx), IsDislike: true));
                }
            }

            // 扩展全量数据：友邻纪念礼 (keeps)
            var keepsakes = new List<GametaNeighborKeepsake>();
            if (obj["keeps"] is JsonArray kArr)
            {
                foreach (var ko in kArr.OfType<JsonObject>())
                {
                    string kn = Str(ko, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(kn))
                        keepsakes.Add(new GametaNeighborKeepsake(Int(ko, "level") ?? 0, kn, ResolveIpx(Str(ko, "pic") ?? Str(ko, "icon"), pageIpx)));
                }
            }

            // 扩展全量数据：友邻旅程任务 (journey)
            var journeyGroups = new List<GametaNeighborJourneyGroup>();
            if (obj["journey"] is JsonArray jArr)
            {
                foreach (var jo in jArr.OfType<JsonObject>())
                {
                    string jn = Str(jo, "name") ?? string.Empty;
                    string jIcon = ResolveIpx(Str(jo, "icon"), pageIpx);
                    var tasks = new List<GametaNeighborJourneyTask>();
                    if (jo["rows"] is JsonArray rArr)
                    {
                        foreach (var ro in rArr.OfType<JsonObject>())
                        {
                            string tTitle = Str(ro, "title") ?? string.Empty;
                            string tDesc = Str(ro, "task") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(tTitle) || !string.IsNullOrWhiteSpace(tDesc))
                                tasks.Add(new GametaNeighborJourneyTask(
                                    tTitle,
                                    tDesc,
                                    Int(ro, "count") ?? 0,
                                    Str(ro, "reward") ?? string.Empty,
                                    ResolveIpx(Str(ro, "icon"), pageIpx)));
                        }
                    }
                    if (tasks.Count > 0)
                        journeyGroups.Add(new GametaNeighborJourneyGroup(jn, jIcon, tasks));
                }
            }

            // 扩展全量数据：友邻房屋阶段 (houses)
            var houses = new List<GametaNeighborHouse>();
            if (obj["houses"] is JsonArray hArr)
            {
                foreach (var ho in hArr.OfType<JsonObject>())
                {
                    string hn = Str(ho, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(hn))
                        houses.Add(new GametaNeighborHouse(
                            Stage: Int(ho, "stage") ?? 0,
                            Name: hn,
                            YardSize: Str(ho, "yard") ?? string.Empty,
                            IndoorsSize: Str(ho, "indoors") ?? string.Empty,
                            UnlockHow: Str(ho, "how") ?? string.Empty,
                            ImageURL: ResolveIpx(Str(ho, "pic"), pageIpx)));
                }
            }

            string dream = Str(obj, "dream") ?? string.Empty;

            var detail = new GametaNeighborDetail(
                Slug: safeSlug,
                Name: Str(obj, "name") ?? safeSlug,
                Nickname: Str(obj, "nick") ?? string.Empty,
                Planet: Str(obj, "planet") ?? string.Empty,
                Galaxy: Str(obj, "galaxy") ?? string.Empty,
                Birthday: bday,
                Schedule: Str(obj, "schedule") ?? string.Empty,
                Lead: Str(obj, "lead") ?? string.Empty,
                ArtURL: ResolveIpx(Str(obj, "art"), pageIpx),
                HeadURL: ResolveIpx(Str(obj, "head"), pageIpx),
                Traits: traits,
                Friends: friends,
                BondLevels: bonds,
                Loves: loves,
                Likes: likes,
                Dislikes: dislikes,
                Gifts: gifts,
                Keepsakes: keepsakes,
                JourneyGroups: journeyGroups,
                Houses: houses,
                Dream: dream);

            await WriteCacheAsync(cacheFile, detail, ct).ConfigureAwait(false);
            return detail;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning("Gameta.FetchUnavailable ErrorType={ErrorType}", ex.GetType().Name);
            return cached;
        }
    }

    private List<GametaNeighborItemCard> ParseNeighborItems(JsonNode? node, Dictionary<string, string> ipxMap)
    {
        var list = new List<GametaNeighborItemCard>();
        if (node is not JsonArray arr) return list;
        foreach (var o in arr.OfType<JsonObject>())
        {
            string name = Str(o, "name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;
            string kind = Str(o, "kind") ?? string.Empty;
            string pic = ResolveIpx(Str(o, "pic") ?? Str(o, "icon"), ipxMap);
            list.Add(new GametaNeighborItemCard(name, kind, pic));
        }
        return list;
    }
}
