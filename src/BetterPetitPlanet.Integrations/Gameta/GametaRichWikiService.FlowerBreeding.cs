using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaRichWikiService
{
    private static readonly Regex BreedingTreeRegex = new(
        @"<div\b[^>]*class=""bf-tree""[^>]*style=""[^""]*width:\s*(?<w>\d+(?:\.\d+)?)px;\s*height:\s*(?<h>\d+(?:\.\d+)?)px;?[^""]*""[^>]*>(?<inner>.*?)(?=<div\b[^>]*class=""bf-tree""|</div>\s*</div>\s*</section>|<!--\]-->\s*</div>)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SvgLineRegex = new(
        @"<line\b[^>]*x1=""(?<x1>[^""]+)""[^>]*y1=""(?<y1>[^""]+)""[^>]*x2=""(?<x2>[^""]+)""[^>]*y2=""(?<y2>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BreedingNodeRegex = new(
        @"<div\b[^>]*class=""nd""[^>]*style=""[^""]*left:\s*(?<left>-?\d+(?:\.\d+)?)px;\s*top:\s*(?<top>-?\d+(?:\.\d+)?)px;?[^""]*""[^>]*>\s*<span\b[^>]*class=""(?<cls>[^""]*)""(?:[^>]*title=""(?<title>[^""]*)"")?[^>]*>(?<imgpart>.*?)</span>\s*<b>(?<label>.*?)</b>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public async Task<GametaFlowerBreedingCatalog> GetFlowerBreedingAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaFlowerBreedingCatalog>("flower_breeding.json", ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt))
        {
            return cached with { FromCache = true };
        }

        try
        {
            string html = await FetchStringWithRetryAsync($"{BaseURL}{LocaleBase}/flowers/breeding/", ct).ConfigureAwait(false);
            CollectIpxMap(html, _globalIpxMap);

            string subtitle = string.Empty;
            var groups = new List<GametaFlowerBreedingGroup>();

            foreach (Match sec in SectionRegex.Matches(html))
            {
                string body = sec.Groups["body"].Value;
                if (string.IsNullOrWhiteSpace(subtitle) && !body.Contains("bf-trees", StringComparison.Ordinal))
                {
                    var pm = Regex.Match(body, @"<p\b[^>]*>(?<p>.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                    if (pm.Success) subtitle = CleanText(pm.Groups["p"].Value);
                }

                if (!body.Contains("bf-trees", StringComparison.Ordinal))
                {
                    continue;
                }

                var h2m = H2Regex.Match(body);
                if (!h2m.Success) continue;

                string h2Html = h2m.Groups["val"].Value;
                string groupName = CleanText(h2Html);
                string shortName = groupName;
                string slug = string.Empty;
                var slugM = Regex.Match(h2Html, @"/flowers/(?<slug>[a-z0-9-]+)/", RegexOptions.IgnoreCase);
                if (slugM.Success) slug = slugM.Groups["slug"].Value;

                string faceIcon = string.Empty;
                var faceM = Regex.Match(body, @"<span\s+class=""face"">(?<f>.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (faceM.Success) faceIcon = ExtractFirstImgSrc(faceM.Groups["f"].Value);

                var trees = new List<GametaBreedingTree>();
                foreach (Match tm in BreedingTreeRegex.Matches(body))
                {
                    double w = double.TryParse(tm.Groups["w"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pw) ? pw : 216;
                    double h = double.TryParse(tm.Groups["h"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ph) ? ph : 240;
                    string treeHtml = tm.Groups["inner"].Value;

                    var lines = new List<GametaBreedingLine>();
                    foreach (Match lm in SvgLineRegex.Matches(treeHtml))
                    {
                        if (TryD(lm.Groups["x1"].Value, out var x1)
                            && TryD(lm.Groups["y1"].Value, out var y1)
                            && TryD(lm.Groups["x2"].Value, out var x2)
                            && TryD(lm.Groups["y2"].Value, out var y2))
                        {
                            lines.Add(new GametaBreedingLine(x1, y1, x2, y2));
                        }
                    }

                    var nodes = new List<GametaBreedingNode>();
                    foreach (Match nm in BreedingNodeRegex.Matches(treeHtml))
                    {
                        double left = TryD(nm.Groups["left"].Value, out var pl) ? pl : 0;
                        double top = TryD(nm.Groups["top"].Value, out var pt) ? pt : 0;
                        string cls = nm.Groups["cls"].Value;
                        string quality = "q-grey";
                        if (cls.Contains("q-gold", StringComparison.OrdinalIgnoreCase)) quality = "q-gold";
                        else if (cls.Contains("q-purple", StringComparison.OrdinalIgnoreCase)) quality = "q-purple";
                        else if (cls.Contains("q-blue", StringComparison.OrdinalIgnoreCase)) quality = "q-blue";

                        string title = WebUtility.HtmlDecode(nm.Groups["title"].Value).Trim();
                        string label = CleanText(nm.Groups["label"].Value);
                        string imgURL = ToFullURL(ExtractFirstImgSrc(nm.Groups["imgpart"].Value));

                        nodes.Add(new GametaBreedingNode(left, top, label, title, quality, imgURL));
                    }

                    if (nodes.Count > 0)
                    {
                        trees.Add(new GametaBreedingTree(w, h, lines, nodes));
                    }
                }

                if (trees.Count > 0)
                {
                    groups.Add(new GametaFlowerBreedingGroup(
                        Slug: string.IsNullOrWhiteSpace(slug) ? shortName : slug,
                        Name: groupName,
                        ShortName: shortName,
                        IconURL: ToFullURL(faceIcon),
                        Trees: trees));
                }
            }

            if (groups.Count > 0)
            {
                var catalog = new GametaFlowerBreedingCatalog(subtitle, groups, _clock.GetUtcNow(), FromCache: false);
                await WriteCacheAsync("flower_breeding.json", catalog, ct).ConfigureAwait(false);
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
            : new GametaFlowerBreedingCatalog(string.Empty, [], _clock.GetUtcNow(), FromCache: false);
    }
}
