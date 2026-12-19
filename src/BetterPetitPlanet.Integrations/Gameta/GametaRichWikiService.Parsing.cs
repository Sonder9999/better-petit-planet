using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaRichWikiService
{
    private static readonly Regex IpxURLRegex = new(
        @"(?<url>/petit-planet/_ipx/(?<params>[^""'\s]+?)(?<rel>/(?:pp|ui)/[^""'\s]+?\.(?:webp|png|jpg|jpeg|svg)))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionRegex = new(
        @"<section\b[^>]*>(?<body>.*?)</section>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex H2Regex = new(
        @"<h2\b[^>]*>(?<val>.*?)</h2>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ImgSrcRegex = new(
        @"<img\b[^>]*\bsrc=""(?<src>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ImgWithClassRegex = new(
        @"<img\b(?<attrs>[^>]+)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private void CollectIpxMap(string html, IDictionary<string, string> target)
    {
        foreach (Match m in IpxURLRegex.Matches(html))
        {
            string url = WebUtility.HtmlDecode(m.Groups["url"].Value);
            string rel = m.Groups["rel"].Value;
            string full = ToFullURL(url);

            if (!target.TryGetValue(rel, out var existing) || ScoreIpxURL(full) > ScoreIpxURL(existing))
            {
                target[rel] = full;
            }
        }
    }

    private static int ScoreIpxURL(string url)
    {
        // 优先选择清晰度适中的变体（例如 w_260 / s_800x450 / w_120 > w_20）
        var wm = Regex.Match(url, @"(?:w_|s_)(\d+)");
        if (wm.Success && int.TryParse(wm.Groups[1].Value, out int w))
        {
            return w;
        }
        return 100;
    }

    private string ResolveIpx(string? relPath, IDictionary<string, string> ipxMap)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return string.Empty;
        string trimmed = relPath.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (ipxMap.TryGetValue(trimmed, out var exact))
        {
            return exact;
        }

        if (trimmed.StartsWith("/petit-planet/", StringComparison.OrdinalIgnoreCase))
        {
            return ToFullURL(trimmed);
        }

        // 回退构造通用 IPX URL
        return $"{BaseURL}/petit-planet/_ipx/q_80{(trimmed.StartsWith('/') ? trimmed : "/" + trimmed)}";
    }

    private static JsonObject? FindPrimaryDataObject(JsonNode? root)
    {
        if (root is not JsonObject ro) return null;
        if (ro["data"] is not JsonObject dataObj) return null;
        foreach (var kv in dataObj)
        {
            if (kv.Value is JsonObject itemObj)
            {
                return itemObj;
            }
        }
        return null;
    }

    private static string ExtractFirstImgSrc(string html)
    {
        var m = ImgSrcRegex.Match(html);
        return m.Success ? WebUtility.HtmlDecode(m.Groups["src"].Value) : string.Empty;
    }

    private static string ExtractImgSrcByClass(string html, string cssClass)
    {
        foreach (Match m in ImgWithClassRegex.Matches(html))
        {
            string attrs = m.Groups["attrs"].Value;
            if (Regex.IsMatch(attrs, $@"\bclass=""[^""]*\b{Regex.Escape(cssClass)}\b[^""]*""", RegexOptions.IgnoreCase))
            {
                var sm = Regex.Match(attrs, @"\bsrc=""(?<src>[^""]+)""", RegexOptions.IgnoreCase);
                if (sm.Success) return WebUtility.HtmlDecode(sm.Groups["src"].Value);
            }
        }
        return ExtractFirstImgSrc(html);
    }

    private static string ExtractSpanByClass(string html, string cssClass)
    {
        var m = Regex.Match(
            html,
            $@"<span\b[^>]*class=""[^""]*\b{Regex.Escape(cssClass)}\b[^""]*""[^>]*>(?<val>.*?)</span>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return m.Success ? CleanText(m.Groups["val"].Value) : string.Empty;
    }

    private static string CleanText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        string noTags = HtmlTagRegex.Replace(html, " ");
        string decoded = WebUtility.HtmlDecode(noTags);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    private string ToFullURL(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        string clean = WebUtility.HtmlDecode(url).Trim();
        if (clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return clean;
        }
        return BaseURL + (clean.StartsWith('/') ? clean : "/" + clean);
    }

    private static string SanitizeSlug(string slug) =>
        Regex.Replace(slug.Trim().Trim('/'), @"[^a-zA-Z0-9\-_]", "");

    private static string? Str(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return node.ToString();
    }

    private static int? Int(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
            if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var si)) return si;
        }
        return null;
    }

    private static double? DoubleVal(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd)) return sd;
        }
        return null;
    }

    private static bool? BoolVal(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    private static bool TryD(string s, out double val) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
}
