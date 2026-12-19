using System.Collections.Immutable;
using System.Text;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Perception;

internal sealed class PickupLanguageRules(AppPathResolver paths)
{
    private readonly AppDataCache<Rules> _locales = new();

    public Rules ForLocale(string locale) => _locales.Get(locale, paths.GetDataSnapshot(), Load);

    private static Rules Load(AppDataSnapshot snapshot, string locale)
    {
        string[]? whitelist = null;
        string[]? blacklist = null;
        var corrections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in VisionFiles.LocaleFallbacks(locale))
        {
            if (VisionFiles.ReadJSON<RuleData>(snapshot.DataPath(Path.Combine("ocr", name, "auto-pick.json")), "AutoPickRules") is not { } data)
                continue;

            whitelist ??= data.Whitelist;
            blacklist ??= data.Blacklist;
            foreach (var (from, to) in data.TypoCorrections ?? [])
            {
                string source = OCRLanguageData.NormalizeText(from);
                string target = OCRLanguageData.NormalizeText(to);
                if (source.Length > 0 && target.Length > 0)
                    corrections.TryAdd(source, target);
            }
        }
        return new(Words(whitelist), Words(blacklist), corrections.OrderByDescending(pair => pair.Key.Length)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal).ToImmutableArray());
    }

    private static ImmutableArray<string> Words(string[]? values) =>
        (values ?? []).Select(OCRLanguageData.NormalizeText).Where(word => word.Length > 0).ToImmutableArray();

    internal sealed record Rules(ImmutableArray<string> Whitelist, ImmutableArray<string> Blacklist,
        ImmutableArray<KeyValuePair<string, string>> Corrections)
    {
        public bool AllowsPickup(string? text, IReadOnlyList<string>? customWhitelist = null,
            IReadOnlyList<string>? customBlacklist = null)
        {
            var effectiveWhitelist = customWhitelist is null ? Whitelist : NormalizeWords(customWhitelist);
            if (effectiveWhitelist.IsDefaultOrEmpty)
                return false;
            var effectiveBlacklist = customBlacklist is null ? Blacklist : NormalizeWords(customBlacklist);
            string original = OCRLanguageData.NormalizeText(text);
            string corrected = Correct(original);
            return !ContainsAny(original, effectiveBlacklist) && !ContainsAny(corrected, effectiveBlacklist) &&
                ContainsAny(corrected, effectiveWhitelist);
        }

        public string? ItemName(string? text)
        {
            string name = Correct(OCRLanguageData.NormalizeText(text));
            return name.EnumerateRunes().Count() >= 2 && name.EnumerateRunes().Any(Rune.IsLetter) &&
                !ContainsAny(name, Whitelist) ? name : null;
        }

        private string Correct(string text)
        {
            foreach (var (from, to) in Corrections)
                text = text.Replace(from, to, StringComparison.OrdinalIgnoreCase);
            return text;
        }

        private static ImmutableArray<string> NormalizeWords(IReadOnlyList<string> values) =>
            values.Select(OCRLanguageData.NormalizeText).Where(word => word.Length > 0).ToImmutableArray();

        private static bool ContainsAny(string text, ImmutableArray<string> words) =>
            words.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record RuleData(string[]? Whitelist, string[]? Blacklist, Dictionary<string, string>? TypoCorrections);
}
