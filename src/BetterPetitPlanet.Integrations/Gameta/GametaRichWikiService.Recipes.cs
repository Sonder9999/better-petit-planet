using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaRichWikiService
{
    private static readonly Regex RecipeGroupLinkRegex = new(
        @"<a\b[^>]*href=""/petit-planet/(?:[a-z0-9-]+/)?recipes/(?<slug>[a-z0-9-]+)/""[^>]*class=""frw""[^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex RecipeCardRegex = new(
        @"<a\b[^>]*href=""/petit-planet/(?:[a-z0-9-]+/)?recipes/(?<slug>[a-z0-9-]+)/""[^>]*class=""rc""[^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static IEnumerable<string> RecipeSlugs(string categoryHtml) =>
        RecipeCardRegex.Matches(categoryHtml).Select(m => m.Groups["slug"].Value.Trim());

    public static bool HasRecipeGroups(GametaRecipesCatalog catalog)
    {
        if (catalog.Groups.Count == 0 || catalog.Recipes.Count == 0)
            return false;
        var counts = catalog.Recipes.ToLookup(r => r.GroupSlug, StringComparer.OrdinalIgnoreCase);
        return counts.Count == catalog.Groups.Count &&
            catalog.Groups.All(g => counts.Contains(g.Slug) && (g.Count <= 0 || g.Count == counts[g.Slug].Count()));
    }

    public async Task<GametaRecipesCatalog> GetRecipesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaRecipesCatalog>("recipes_catalog.json", ct).ConfigureAwait(false);
        var rules = Rules;
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt) && HasRecipeGroups(cached))
        {
            return ClassifyRecipes(cached with { FromCache = true }, rules);
        }

        try
        {
            string html = await FetchStringWithRetryAsync($"{BaseURL}{LocaleBase}/recipes/", ct).ConfigureAwait(false);
            CollectIpxMap(html, _globalIpxMap);

            var groups = new List<GametaRecipeGroup>();
            foreach (Match gm in RecipeGroupLinkRegex.Matches(html))
            {
                string slug = gm.Groups["slug"].Value.Trim();
                string inner = gm.Groups["inner"].Value;
                string icon = ExtractFirstImgSrc(inner);
                int count = 0;
                var cntMatch = Regex.Match(inner, @"<span\s+class=""n"">(?<n>\d+)</span>", RegexOptions.IgnoreCase);
                if (cntMatch.Success)
                {
                    int.TryParse(cntMatch.Groups["n"].Value, out count);
                }

                string rawText = CleanText(Regex.Replace(inner, @"<span\s+class=""n"">.*?</span>", "", RegexOptions.Singleline));
                if (!string.IsNullOrWhiteSpace(slug) && !string.IsNullOrWhiteSpace(rawText))
                {
                    groups.Add(new GametaRecipeGroup(slug, rawText, count, ToFullURL(icon)));
                }
            }

            // The hub sections describe cooking methods/events. Only category pages list true group membership.
            var memberships = new ConcurrentDictionary<string, GametaRecipeGroup>(StringComparer.OrdinalIgnoreCase);
            await Parallel.ForEachAsync(groups, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, _options.MaxConcurrency),
                CancellationToken = ct
            }, async (group, token) =>
            {
                string page = await FetchStringWithRetryAsync($"{BaseURL}{LocaleBase}/recipes/{group.Slug}/", token).ConfigureAwait(false);
                foreach (string slug in RecipeSlugs(page))
                    if (!string.IsNullOrWhiteSpace(slug))
                        memberships.TryAdd(slug, group);
            }).ConfigureAwait(false);

            var groupByName = groups.ToDictionary(g => g.Name, g => g, StringComparer.OrdinalIgnoreCase);
            var recipes = new List<GametaRecipeSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match sec in SectionRegex.Matches(html))
            {
                ct.ThrowIfCancellationRequested();
                string body = sec.Groups["body"].Value;
                var h2m = H2Regex.Match(body);
                string fallbackGroupName = h2m.Success ? CleanText(h2m.Groups["val"].Value) : string.Empty;
                string fallbackGroupSlug = groupByName.TryGetValue(fallbackGroupName, out var fallbackGrp) ? fallbackGrp.Slug : string.Empty;

                foreach (Match cm in RecipeCardRegex.Matches(body))
                {
                    string slug = cm.Groups["slug"].Value.Trim();
                    if (!seen.Add(slug)) continue;

                    string groupSlug = memberships.TryGetValue(slug, out var group) ? group.Slug : fallbackGroupSlug;
                    string groupName = group is not null ? group.Name : fallbackGroupName;

                    string inner = cm.Groups["inner"].Value;
                    string cardBg = ExtractImgSrcByClass(inner, "art");
                    string dishImg = ExtractImgSrcByClass(inner, "dish");
                    string typeName = ExtractSpanByClass(inner, "ty");
                    string name = ExtractSpanByClass(inner, "rc-name");

                    var ings = new List<GametaRecipeIngredient>();
                    foreach (Match im in Regex.Matches(inner, @"<span\s+class=""rc-ing"">(?<body>.*?)</span>\s*(?=<span\s+class=""rc-ing""|<!--\]-->)", RegexOptions.Singleline))
                    {
                        string ib = im.Groups["body"].Value;
                        string ingIcon = ExtractFirstImgSrc(ib);
                        int ingCount = 1;
                        var xm = Regex.Match(ib, @"<span\s+class=""x"">x(?<n>\d+)</span>", RegexOptions.IgnoreCase);
                        if (xm.Success && int.TryParse(xm.Groups["n"].Value, out int parsedN))
                        {
                            ingCount = parsedN;
                        }
                        string ingName = ExtractSpanByClass(ib, "ell");
                        if (!string.IsNullOrWhiteSpace(ingName))
                        {
                            ings.Add(new GametaRecipeIngredient(ingName, ingCount, ToFullURL(ingIcon)));
                        }
                    }

                    string fxName = string.Empty;
                    string fxIcon = string.Empty;
                    var fxMatch = Regex.Match(inner, @"<span\s+class=""rc-fx"">(?<fx>.*?)</span>\s*</span>\s*$", RegexOptions.Singleline);
                    if (fxMatch.Success)
                    {
                        string fxBody = fxMatch.Groups["fx"].Value;
                        fxIcon = ExtractFirstImgSrc(fxBody);
                        var tm = Regex.Match(fxBody, @"<span\s+class=""t"">(?<t>.*?)</span>", RegexOptions.Singleline);
                        fxName = tm.Success ? CleanText(tm.Groups["t"].Value) : CleanText(fxBody);
                    }

                    recipes.Add(new GametaRecipeSummary(
                        Slug: slug,
                        Name: string.IsNullOrWhiteSpace(name) ? slug : name,
                        GroupSlug: groupSlug,
                        GroupName: groupName,
                        TypeName: typeName,
                        CardBgURL: ToFullURL(cardBg),
                        DishImageURL: ToFullURL(dishImg),
                        Ingredients: ings,
                        EffectName: fxName,
                        EffectIconURL: ToFullURL(fxIcon)));
                }
            }

            if (recipes.Count > 0)
            {
                var catalog = new GametaRecipesCatalog(groups, recipes, _clock.GetUtcNow(), FromCache: false);
                await WriteCacheAsync("recipes_catalog.json", catalog, ct).ConfigureAwait(false);
                return ClassifyRecipes(catalog, rules);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning("Gameta.FetchUnavailable ErrorType={ErrorType}", ex.GetType().Name);
        }

        return cached is not null
            ? ClassifyRecipes(cached with { FromCache = true }, rules)
            : new GametaRecipesCatalog([], [], _clock.GetUtcNow(), FromCache: false);
    }

    private static GametaRecipesCatalog ClassifyRecipes(GametaRecipesCatalog catalog, GametaWikiRules rules) =>
        catalog with
        {
            Recipes = catalog.Recipes.Select(recipe => recipe with
            {
                Ingredients = recipe.Ingredients.Select(rules.ClassifyIngredient).ToArray(),
                IsNoEffect = rules.IsNoEffect(recipe.EffectName)
            }).ToArray()
        };

    public async Task<GametaRecipeDetail?> GetRecipeDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        string safeSlug = SanitizeSlug(slug);
        string cacheFile = $"recipe_{safeSlug}.json";

        var rules = Rules;
        var cached = ClassifyDetail(await TryReadCacheAsync<GametaRecipeDetail>(cacheFile, ct).ConfigureAwait(false), rules);
        // 若旧缓存缺少全量扩展字段（ObtainWays / MasteryLevels），自动触发重新拉取并升级缓存
        if (!forceRefresh && cached is not null && cached.MasteryLevels is not null && cached.ObtainWays is not null)
        {
            return cached;
        }

        try
        {
            var payloadTask = FetchStringWithRetryAsync($"{BaseURL}{LocaleBase}/recipes/{safeSlug}/_payload.json", ct);
            var htmlTask = FetchStringOrNullAsync($"{BaseURL}{LocaleBase}/recipes/{safeSlug}/", ct);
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

            string name = Str(obj, "name") ?? safeSlug;
            string groupName = Str(obj, "groupName") ?? Str(obj, "kind") ?? string.Empty;
            string typeName = Str(obj, "type") ?? string.Empty;
            string dishImg = ResolveIpx(Str(obj, "pic"), pageIpx);
            string cardBg = ResolveIpx(Str(obj, "card"), pageIpx);
            string lead = Str(obj, "lead") ?? string.Empty;
            string line = Str(obj, "line") ?? string.Empty;
            string cookware = Str(obj, "cookware") ?? string.Empty;

            var factsObj = obj["facts"] as JsonObject;
            string cookIcon = ResolveIpx(Str(factsObj, "cookIcon"), pageIpx);
            var facts = new List<GametaRecipeFact>();
            if (!string.IsNullOrWhiteSpace(groupName)) facts.Add(new("Wiki.Fact.Group", groupName));
            if (!string.IsNullOrWhiteSpace(typeName)) facts.Add(new("Wiki.Fact.Type", typeName));
            if (factsObj is not null)
            {
                if (Int(factsObj, "chef") is int chef && chef > 0) facts.Add(new("Wiki.Fact.Chef", chef.ToString(CultureInfo.InvariantCulture)));
                if (!string.IsNullOrWhiteSpace(cookware)) facts.Add(new("Wiki.Fact.Cookware", cookware, cookIcon));
                if (Int(factsObj, "seconds") is int sec && sec > 0) facts.Add(new("Wiki.Fact.Seconds", sec.ToString(CultureInfo.InvariantCulture)));
                if (!string.IsNullOrWhiteSpace(Str(factsObj, "taste"))) facts.Add(new("Wiki.Fact.Taste", Str(factsObj, "taste")!));
                if (Int(factsObj, "energy") is int en && en != 0) facts.Add(new("Wiki.Fact.Energy", en > 0 ? $"+{en}" : en.ToString(CultureInfo.InvariantCulture)));
                if (Int(factsObj, "sell") is int sell && sell > 0) facts.Add(new("Wiki.Fact.Sell", sell.ToString(CultureInfo.InvariantCulture)));
                if (Int(factsObj, "keeps") is int keeps && keeps > 0) facts.Add(new("Wiki.Fact.Keeps", keeps.ToString(CultureInfo.InvariantCulture)));
            }

            var ings = new List<GametaRecipeIngredient>();
            if (obj["ings"] is JsonArray ingsArr)
            {
                foreach (var n in ingsArr.OfType<JsonObject>())
                {
                    string iname = Str(n, "name") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(iname)) continue;
                    int cnt = Int(n, "n") ?? 1;
                    string pic = ResolveIpx(Str(n, "pic"), pageIpx);
                    ings.Add(new GametaRecipeIngredient(iname, cnt, pic));
                }
            }

            var effects = new List<GametaRecipeEffectDetail>();
            if (obj["effects"] is JsonArray fxArr)
            {
                foreach (var n in fxArr.OfType<JsonObject>())
                {
                    string ename = Str(n, "name") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(ename)) continue;
                    string etext = Str(n, "text") ?? string.Empty;
                    int? chance = Int(n, "chance");
                    string eicon = ResolveIpx(Str(n, "icon"), pageIpx);
                    effects.Add(new GametaRecipeEffectDetail(ename, etext, chance, eicon));
                }
            }

            var lovedBy = new List<string>();
            if (obj["lovedBy"] is JsonArray lbArr)
            {
                foreach (var n in lbArr)
                {
                    if (n is JsonObject lo && Str(lo, "name") is string ln && !string.IsNullOrWhiteSpace(ln))
                        lovedBy.Add(ln);
                    else if (n is JsonValue lv && lv.TryGetValue<string>(out var ls) && !string.IsNullOrWhiteSpace(ls))
                        lovedBy.Add(ls);
                }
            }

            // 扩展全量数据：获取途径/解锁条件 (ways)
            var obtainWays = new List<GametaRecipeObtainWay>();
            if (obj["ways"] is JsonArray waysArr)
            {
                foreach (var wo in waysArr.OfType<JsonObject>())
                {
                    string title = Str(wo, "head") ?? Str(wo, "title") ?? string.Empty;
                    string desc = Str(wo, "text") ?? Str(wo, "desc") ?? string.Empty;
                    string icon = ResolveIpx(Str(wo, "icon"), pageIpx);
                    var faces = new List<GametaNeighborFriend>();
                    if (wo["faces"] is JsonArray faceArr)
                    {
                        foreach (var fo in faceArr.OfType<JsonObject>())
                        {
                            string fn = Str(fo, "name") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(fn))
                                faces.Add(new GametaNeighborFriend(Str(fo, "slug") ?? string.Empty, fn, ResolveIpx(Str(fo, "head"), pageIpx)));
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(desc))
                        obtainWays.Add(new GametaRecipeObtainWay(title, desc, icon, faces));
                }
            }

            // 扩展全量数据：熟练度等级表 (levels)
            var masteryLevels = new List<GametaRecipeMasteryLevel>();
            if (obj["levels"] is JsonArray lvArr)
            {
                foreach (var lo in lvArr.OfType<JsonObject>())
                {
                    masteryLevels.Add(new GametaRecipeMasteryLevel(
                        Level: Int(lo, "level") ?? 0,
                        Name: Str(lo, "name") ?? string.Empty,
                        FromExp: Int(lo, "from") ?? 0,
                        Star1Rate: Int(lo, "star1") ?? 0,
                        Star2Rate: Int(lo, "star2") ?? 0,
                        ExtraPrice: Int(lo, "extra_price") ?? 0,
                        Unlocks: (Str(lo, "unlocks") ?? string.Empty).Replace("\n", " · ")));
                }
            }

            // 扩展全量数据：更高阶菜谱推荐 (better)
            GametaRecipeUpgradeHint? betterRecipe = null;
            if (obj["better"] is JsonObject bo && !string.IsNullOrWhiteSpace(Str(bo, "name")))
            {
                betterRecipe = new GametaRecipeUpgradeHint(
                    Slug: Str(bo, "slug") ?? string.Empty,
                    Name: Str(bo, "name")!,
                    DishImageURL: ResolveIpx(Str(bo, "pic"), pageIpx),
                    TypeName: Str(bo, "type") ?? string.Empty);
            }

            var detail = new GametaRecipeDetail(
                Slug: safeSlug,
                Name: name,
                GroupName: groupName,
                TypeName: typeName,
                DishImageURL: dishImg,
                CardBgURL: cardBg,
                Lead: lead,
                QuoteLine: line,
                CookwareName: cookware,
                CookwareIconURL: cookIcon,
                Facts: facts,
                Ingredients: ings,
                Effects: effects,
                LovedByNeighbors: lovedBy,
                ObtainWays: obtainWays,
                MasteryLevels: masteryLevels,
                BetterRecipe: betterRecipe);

            await WriteCacheAsync(cacheFile, detail, ct).ConfigureAwait(false);
            return ClassifyDetail(detail, rules);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning("Gameta.FetchUnavailable ErrorType={ErrorType}", ex.GetType().Name);
            return cached;
        }
    }

    private static GametaRecipeDetail? ClassifyDetail(GametaRecipeDetail? detail, GametaWikiRules rules) =>
        detail is null ? null : detail with
        {
            Ingredients = detail.Ingredients.Select(rules.ClassifyIngredient).ToArray(),
            Effects = detail.Effects.Where(effect => !rules.IsNoEffect(effect.Name)).ToArray()
        };
}
