using System.Collections.Immutable;
using System.Text;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Perception;

public sealed class OCRLanguageData(AppPathResolver paths)
{
    private static readonly ImmutableArray<string> DefaultReconnectKeywords =
        ["重新连接", "断开连接", "重连", "reconnect", "disconnected"];
    private static readonly ImmutableArray<string> DefaultDailyRefreshKeywords =
        ["每日刷新", "每日重置", "新的一天", "dailyreset", "dailyrefresh"];

    private readonly AppDataCache<Language> _cache = new();

    public Language ForLocale(string locale, AppDataSnapshot? snapshot = null) =>
        _cache.Get(locale, snapshot ?? paths.GetDataSnapshot(), Load);

    private static Language Load(AppDataSnapshot snapshot, string locale)
    {
        string[]? characters = null;
        string[]? headers = null;
        string[]? names = null;
        NoticeKeywordData? notice = null;
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        var exact = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] fallbacks = VisionFiles.LocaleFallbacks(locale).ToArray();
        foreach (string name in fallbacks)
        {
            characters ??= Read<string[]>(snapshot, name, "characters");
            headers ??= Read<string[]>(snapshot, name, "post-catch-headers");
            names ??= Read<string[]>(snapshot, name, "collectible-names");
            notice ??= Read<NoticeKeywordData>(snapshot, name, "notice-keywords");
        }
        foreach (string name in fallbacks.Reverse())
        {
            if (Read<Corrections>(snapshot, name, "collectible-corrections") is not { } corrections)
                continue;
            Merge(corrections.CharReplacements, replacements, singleRune: true);
            Merge(corrections.ExactReplacements, exact, singleRune: false);
        }

        var reconnect = NormalizeKeywords(notice?.Reconnect);
        var dailyRefresh = NormalizeKeywords(notice?.DailyRefresh);
        return new((characters ?? []).ToImmutableArray(), NormalizeSet(headers), NormalizeSet(names),
            replacements.ToImmutableDictionary(StringComparer.Ordinal), exact.ToImmutableDictionary(StringComparer.Ordinal),
            reconnect.IsEmpty ? DefaultReconnectKeywords : reconnect,
            dailyRefresh.IsEmpty ? DefaultDailyRefreshKeywords : dailyRefresh);
    }

    private static T? Read<T>(AppDataSnapshot snapshot, string locale, string key) where T : class =>
        VisionFiles.ReadJSON<T>(snapshot.DataPath(Path.Combine("ocr", locale, key + ".json")), key);

    private static void Merge(Dictionary<string, string>? entries, Dictionary<string, string> target, bool singleRune)
    {
        if (entries is null)
            return;
        foreach (var (from, to) in entries)
        {
            string key = NormalizeText(from);
            string value = NormalizeText(to);
            if (key.Length > 0 && value.Length > 0 && (!singleRune || key.EnumerateRunes().Count() == 1))
                target[key] = value;
        }
    }

    private static ImmutableHashSet<string> NormalizeSet(string[]? entries) =>
        (entries ?? []).Select(NormalizeText).Where(value => value.Length > 0).ToImmutableHashSet(StringComparer.Ordinal);

    private static ImmutableArray<string> NormalizeKeywords(string[]? entries) =>
        (entries ?? []).Select(entry => NormalizeText(entry).ToLowerInvariant())
            .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToImmutableArray();

    public static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var cleaned = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (!Rune.IsWhiteSpace(rune) && !Rune.IsPunctuation(rune) && !Rune.IsControl(rune))
                cleaned.Append(rune.ToString());
        }
        return cleaned.ToString();
    }

    public sealed record Language(
        ImmutableArray<string> Characters,
        ImmutableHashSet<string> PostCatchHeaders,
        ImmutableHashSet<string> CollectibleNames,
        ImmutableDictionary<string, string> CharReplacements,
        ImmutableDictionary<string, string> ExactReplacements,
        ImmutableArray<string> ReconnectKeywords = default,
        ImmutableArray<string> DailyRefreshKeywords = default)
    {
        public string NormalizeCollectible(string? text)
        {
            string normalized = NormalizeText(text);
            var corrected = new StringBuilder(normalized.Length);
            foreach (var rune in normalized.EnumerateRunes())
            {
                string key = rune.ToString();
                corrected.Append(CharReplacements.GetValueOrDefault(key, key));
            }
            string result = corrected.ToString();
            return ExactReplacements.GetValueOrDefault(result, result);
        }
    }

    private sealed record Corrections(Dictionary<string, string>? CharReplacements, Dictionary<string, string>? ExactReplacements);
    private sealed record NoticeKeywordData(string[]? Reconnect, string[]? DailyRefresh);
}
