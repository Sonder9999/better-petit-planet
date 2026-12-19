using System.Globalization;

namespace BetterPetitPlanet.Core.Localization;

public interface ILocalizationService
{
    CultureInfo UICulture { get; }

    string GetString(string key, IReadOnlyDictionary<string, object?>? parameters = null);
}
