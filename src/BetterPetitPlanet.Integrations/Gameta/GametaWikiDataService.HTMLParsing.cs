using System.Net;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaWikiDataService
{
    private static readonly Regex SectionRegex = new(
        @"<section\b[^>]*>(?<body>.*?)</section>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SectionHeadingRegex = new(
        @"<h2\b[^>]*>(?<title>.*?)</h2>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AnchorCardRegex = new(
        @"<a\b[^>]*\bhref\s*=\s*[""'](?<href>/petit-planet/(?:[a-z0-9-]+/)?(?<cat>[a-z0-9-]+)/(?<slug>[a-z0-9-]+)/?)[""'][^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ImageSrcRegex = new(
        @"<img\b[^>]*\bsrc\s*=\s*[""'](?<src>[^""']+)[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex CardNameRegex = new(
        @"<span\b[^>]*class\s*=\s*[""'][^""']*\bcb-name\b[^""']*[""'][^>]*>(?<val>.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex CardNickRegex = new(
        @"<span\b[^>]*class\s*=\s*[""'][^""']*\bcb-nick\b[^""']*[""'][^>]*>(?<val>.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex CardChipRegex = new(
        @"<span\b[^>]*class\s*=\s*[""'][^""']*\bchip-b\b[^""']*[""'][^>]*>(?<val>.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private List<WikiItemSummary> ParseCategoryItemsFromHtml(WikiCategory category, string categorySlug, string html)
    {
        var results = new List<WikiItemSummary>();
        var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string fallbackSubCategory = _messages?.GetCategoryDisplayName(category) ?? categorySlug;

        MatchCollection sections = SectionRegex.Matches(html);
        if (sections.Count > 0)
        {
            foreach (Match section in sections)
            {
                string body = section.Groups["body"].Value;
                string sectionTitle = CleanHtmlText(SectionHeadingRegex.Match(body).Groups["title"].Value);
                string subCategory = string.IsNullOrWhiteSpace(sectionTitle) ? fallbackSubCategory : sectionTitle;
                ExtractCardsFromHtmlFragment(category, categorySlug, body, subCategory, results, seenSlugs);
            }
        }

        if (results.Count == 0)
        {
            ExtractCardsFromHtmlFragment(category, categorySlug, html, fallbackSubCategory, results, seenSlugs);
        }

        return results;
    }

    private void ExtractCardsFromHtmlFragment(
        WikiCategory category,
        string categorySlug,
        string fragment,
        string subCategory,
        List<WikiItemSummary> results,
        HashSet<string> seenSlugs)
    {
        foreach (Match match in AnchorCardRegex.Matches(fragment))
        {
            string matchedCat = match.Groups["cat"].Value;
            if (!string.Equals(matchedCat, categorySlug, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string slug = match.Groups["slug"].Value.Trim();
            if (string.IsNullOrWhiteSpace(slug)
                || slug.Equals("_payload.json", StringComparison.OrdinalIgnoreCase)
                || !seenSlugs.Add(slug))
            {
                continue;
            }

            string inner = match.Groups["inner"].Value;
            string name = CleanHtmlText(CardNameRegex.Match(inner).Groups["val"].Value);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = CleanHtmlText(inner);
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                name = slug;
            }

            string nick = CleanHtmlText(CardNickRegex.Match(inner).Groups["val"].Value)
                .Trim('\u201C', '\u201D', '"', '\'');
            string chip = CleanHtmlText(CardChipRegex.Match(inner).Groups["val"].Value);
            string rawImg = WebUtility.HtmlDecode(ImageSrcRegex.Match(inner).Groups["src"].Value);
            string iconURL = ResolveAssetURL(rawImg);

            results.Add(new WikiItemSummary(
                Id: slug,
                Slug: slug,
                Category: category,
                Name: name,
                SubCategory: subCategory,
                RarityOrTag: chip,
                IconURL: iconURL,
                SellPrice: null,
                ShortNote: nick));
        }
    }

    private static string CleanHtmlText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string stripped = HtmlTagRegex.Replace(raw, string.Empty);
        string decoded = WebUtility.HtmlDecode(stripped);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }
}
