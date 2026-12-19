using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.AutoInstrument.Skins;

public sealed class ReferenceSkinCatalog(AppPathResolver paths)
{
    private readonly Lazy<IReadOnlyList<ReferenceSkinDefinition>> _definitions = new(() => Read(paths));
    public IReadOnlyList<ReferenceSkinDefinition> Definitions => _definitions.Value;

    internal string AssetDirectory => paths.AssetPath("AutoInstrument/Reference");

    public ReferenceSkinDefinition? Find(string id) => Definitions.FirstOrDefault(definition =>
        GetSelectionId(definition).Equals(id, StringComparison.OrdinalIgnoreCase));

    public static string GetSelectionId(ReferenceSkinDefinition definition) => definition.Id == "nahida"
        ? InstrumentSkin.DefaultId : $"builtin:{definition.Id}";

    private static IReadOnlyList<ReferenceSkinDefinition> Read(AppPathResolver paths)
    {
        try
        {
            using var stream = File.OpenRead(paths.AssetPath("AutoInstrument/Reference/catalog.json"));
            if (stream.Length > 1024 * 1024)
                throw new InvalidDataException("AutoInstrument.Skin.ReferenceCatalogTooLarge");
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, MaxDepth = 32 };
            return Array.AsReadOnly(JsonSerializer.Deserialize<ReferenceSkinDefinition[]>(stream, options) ?? []);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("AutoInstrument.ReferenceCatalogUnavailable ErrorType={0}", error.GetType().Name);
            return Array.Empty<ReferenceSkinDefinition>();
        }
    }
}
