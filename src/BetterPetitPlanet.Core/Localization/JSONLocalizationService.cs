using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.Localization;

public sealed class JSONLocalizationService(AppPathResolver paths, Func<string?> language,
    AppPathResolver? fallbackPaths = null) : ILocalizationService
{
    private static readonly CultureInfo DefaultCulture = CultureInfo.GetCultureInfo(GeneralConfig.DefaultUILanguage);
    private readonly AppDataCache<Dictionary<string, string>> _packs = new();
    private readonly AppDataCache<Dictionary<string, string>> _fallbackPacks = new();

    public JSONLocalizationService(AppPathResolver paths, IConfigService config)
        : this(paths, () => config.Config.General.UILanguage) { }

    public CultureInfo UICulture
    {
        get
        {
            string? locale = language();
            if (string.IsNullOrWhiteSpace(locale))
                return DefaultCulture;
            try { return CultureInfo.GetCultureInfo(locale); }
            catch (CultureNotFoundException) { return DefaultCulture; }
        }
    }

    public string GetString(string key, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var culture = UICulture;
        var primary = paths.GetDataSnapshot();
        var fallback = fallbackPaths?.GetDataSnapshot();
        string? template = null;
        for (var candidate = culture; candidate.Name.Length > 0 && template is null; candidate = candidate.Parent)
            template = FindString(primary, fallback, candidate.Name, key);
        string result = template ?? FindString(primary, fallback, DefaultCulture.Name, key) ?? key;

        if (parameters is not null)
            foreach (var (name, value) in parameters)
                result = result.Replace("{" + name + "}", Convert.ToString(value, culture), StringComparison.Ordinal);
        return result;
    }

    private string? FindString(AppDataSnapshot primary, AppDataSnapshot? fallback, string locale, string key) =>
        _packs.Get(locale, primary, LoadPack).GetValueOrDefault(key) ??
        (fallback is null ? null : _fallbackPacks.Get(locale, fallback, LoadPack).GetValueOrDefault(key));

    private static Dictionary<string, string> LoadPack(AppDataSnapshot snapshot, string locale)
    {
        try
        {
            string file = snapshot.AssetPath(Path.Combine("Locales", locale + ".json"));
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("LocalizationPackUnavailable Locale={0} ErrorType={1}", locale, error.GetType().Name);
            return [];
        }
    }
}
