using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.Core;
using OpenCvSharp;

namespace BetterPetitPlanet.Perception;

internal static class VisionFiles
{
    private static readonly JsonSerializerOptions JSONOptions = new() { PropertyNameCaseInsensitive = true };

    public static T? ReadJSON<T>(string path, string assetKind) where T : class
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, JSONOptions);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("VisionAssetUnavailable AssetKind={0} ErrorType={1}", assetKind, error.GetType().Name);
            return null;
        }
    }

    public static IEnumerable<string> LocaleFallbacks(string locale)
    {
        if (!string.IsNullOrEmpty(locale) && locale.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
        {
            yield return locale;
            int separator = locale.LastIndexOf('-');
            while (separator > 0)
            {
                locale = locale[..separator];
                yield return locale;
                separator = locale.LastIndexOf('-');
            }
            if (string.Equals(locale, "common", StringComparison.OrdinalIgnoreCase))
                yield break;
        }
        yield return "common";
    }
}

internal sealed class VisionTemplateCatalog(AppPathResolver paths)
{
    private static readonly string[] Keys =
    [
        "scene/ChatInput", "scene/InventoryClose", "scene/MapClose", "scene/Settings", "dialog/Advance",
        "stamina/NoFood", "tools/TabKey", "highlight_pins/FishHook", "highlight_pins/Bug", "highlight_pins/BeachCreature",
        .. Enum.GetValues<GameTool>().Where(tool => tool != GameTool.Unknown).SelectMany(tool =>
            new[] { $"tools/{tool}", $"tools/{tool}.action", $"tool_wheel/{tool}", $"tool_wheel/{tool}.selected" })
    ];
    private readonly AppDataCache<Task<VisionTemplateSet>> _loaded = new();

    public Task<VisionTemplateSet> Prepare(string locale) =>
        _loaded.Get(locale, paths.GetDataSnapshot(), static (snapshot, name) => Task.Run(() => LoadLocale(snapshot, name)));

    private static VisionTemplateSet LoadLocale(AppDataSnapshot snapshot, string locale)
    {
        var templates = new Dictionary<string, GrayTemplate>(StringComparer.Ordinal);
        foreach (string key in Keys)
        {
            if (LoadTemplate(snapshot, locale, key) is { } template)
                templates.Add(key, template);
        }
        return new(templates);
    }

    public GrayTemplate? LoadTemplate(string locale, string key) => LoadTemplate(paths.GetDataSnapshot(), locale, key);

    private static GrayTemplate? LoadTemplate(AppDataSnapshot snapshot, string locale, string key)
    {
        foreach (string path in snapshot.TemplateCandidates(locale, key + ".png"))
        {
            if (!File.Exists(path))
                continue;
            try
            {
                byte[] encoded = File.ReadAllBytes(path);
                using var image = Cv2.ImDecode(encoded, ImreadModes.Grayscale);
                if (image.Empty() || image.Width > 512 || image.Height > 512)
                    continue;
                Cv2.MeanStdDev(image, out _, out Scalar deviation);
                if (deviation.Val0 < 1)
                    continue;
                if (key.StartsWith("tool_wheel/", StringComparison.Ordinal))
                {
                    Cv2.Resize(image, image, new Size(Math.Max(8, image.Width / 2), Math.Max(8, image.Height / 2)),
                        interpolation: InterpolationFlags.Area);
                }
                image.GetArray(out byte[] pixels);
                return new GrayTemplate(image.Width, image.Height, pixels);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OpenCVException)
            {
                Trace.TraceWarning("VisionTemplateUnavailable Template={0} ErrorType={1}", key, error.GetType().Name);
            }
        }
        return null;
    }
}

internal sealed class VisionTemplateSet(Dictionary<string, GrayTemplate> templates)
{
    public GrayTemplate? Get(string key) => templates.GetValueOrDefault(key);
}

internal sealed record GrayTemplate(int Width, int Height, byte[] Pixels)
{
    public Mat Open() => Mat.FromPixelData(Height, Width, MatType.CV_8UC1, Pixels);
}
