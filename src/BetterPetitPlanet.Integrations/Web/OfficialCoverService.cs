using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Web;

public sealed record OfficialCoverVisuals
{
    public string BackgroundURL { get; init; } = "https://planet.mihoyo.com/_nuxt/img/bg-1.6a2cfc2.jpg";
    public string ForegroundURL { get; init; } = "https://planet.mihoyo.com/_nuxt/img/character-foreground.0888a19.png";
    public string StarrySkyURL { get; init; } = "https://planet.mihoyo.com/_nuxt/img/starry-sky@2x.c86a4f8.png";
    public string VideoURL { get; init; } = "";
    public string? LocalVideoPath { get; init; }
    public string? LocalBackgroundPath { get; init; }
    public bool IsHoYoPlayBackground { get; init; }
}

public sealed class OfficialCoverService
{
    private const string HoYoPlayBasicInfoURL =
        "https://hyp-api.mihoyo.com/hyp/hyp-connect/api/getAllGameBasicInfo?launcher_id=jGHBHlcOq1&language=zh-cn";
    private const string TargetGameBiz = "hyg_cn";
    private const string TargetGameId = "ERYDdvf0w8";
    private static readonly string[] VideoExtensions = [".mp4", ".webm"];
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private readonly AppPathResolver _cache;
    private readonly HttpClient _HTTPClient;
    private readonly RemoteAssetCache _assets;
    private readonly ILogger<OfficialCoverService>? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public OfficialCoverService(AppPathResolver paths, HttpClient client, ILogger<OfficialCoverService>? logger = null)
    {
        _cache = new(paths.CachePath("official-cover"));
        _HTTPClient = client;
        _assets = new(_cache, client, [.. VideoExtensions, .. ImageExtensions]);
        _logger = logger;
    }

    public OfficialCoverVisuals GetCachedVisuals()
    {
        var saved = JSONStorage.Read<CoverManifest>(_cache.AppPath("cover_manifest.json"));
        return saved is null ? new() : ToVisuals(saved);
    }

    public async Task<OfficialCoverVisuals> FetchLatestCoverVisualsAsync(CancellationToken cancellationToken = default,
        bool downloadVideo = true, Func<OfficialCoverVisuals, Task>? posterReady = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string manifestPath = _cache.AppPath("cover_manifest.json");
            var cached = JSONStorage.Read<CoverManifest>(manifestPath);
            string JSON = await _HTTPClient.GetStringAsync(HoYoPlayBasicInfoURL, cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(JSON) is not JsonObject root || Integer(root, "retcode") != 0 ||
                (root["data"] as JsonObject)?["game_info_list"] is not JsonArray games)
                return cached is null ? new() : ToVisuals(cached);

            var game = games.OfType<JsonObject>().FirstOrDefault(item =>
                item["game"] is JsonObject details &&
                (Text(details, "biz") == TargetGameBiz || Text(details, "id") == TargetGameId));
            if (game?["backgrounds"] is not JsonArray backgrounds)
                return cached is null ? new() : ToVisuals(cached);

            var titles = backgrounds.OfType<JsonObject>().ToArray();
            var selected = titles.FirstOrDefault(item => Text(item, "type") == "BACKGROUND_TYPE_VIDEO" &&
                ReadURL(item, "video") is not null) ?? titles.FirstOrDefault();
            if (selected is null)
                return cached is null ? new() : ToVisuals(cached);
            string? videoURL = ReadURL(selected, "video");
            string? backgroundURL = ReadURL(selected, "background");
            if (videoURL is null && backgroundURL is null)
                return cached is null ? new() : ToVisuals(cached);


            string? image = backgroundURL is null ? null : await _assets.GetAsync(backgroundURL, 20 * 1024 * 1024,
                TimeSpan.FromDays(7), ImageExtensions, null, cancellationToken).ConfigureAwait(false);
            string? videoFileName = videoURL == cached?.VideoURL ? cached?.LocalVideoFileName : null;
            var manifest = new CoverManifest(backgroundURL, videoURL, videoFileName, Path.GetFileName(image));
            JSONStorage.Write(manifestPath, manifest);
            if (!downloadVideo || videoURL is null)
                return ToVisuals(manifest);

            if (posterReady is not null)
                await posterReady(ToVisuals(manifest)).ConfigureAwait(false);
            string? video = await _assets.GetAsync(videoURL, 192 * 1024 * 1024,
                TimeSpan.FromDays(7), VideoExtensions, null, cancellationToken).ConfigureAwait(false);
            if (video is not null && Path.GetFileName(video) != manifest.LocalVideoFileName)
            {
                manifest = manifest with { LocalVideoFileName = Path.GetFileName(video) };
                JSONStorage.Write(manifestPath, manifest);
            }
            return ToVisuals(manifest);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            _logger?.LogWarning("Cover.Unavailable ErrorType={ErrorType}", error.GetType().Name);
            return GetCachedVisuals();
        }
        finally
        {
            _gate.Release();
        }
    }

    private OfficialCoverVisuals ToVisuals(CoverManifest manifest)
    {
        var visuals = new OfficialCoverVisuals
        {
            LocalVideoPath = ResolveCachedFile(manifest.LocalVideoFileName),
            LocalBackgroundPath = ResolveCachedFile(manifest.LocalBackgroundFileName),
            VideoURL = ValidateURL(manifest.VideoURL) ?? ""
        };
        return ValidateURL(manifest.BackgroundURL) is { } background
            ? visuals with { BackgroundURL = background, IsHoYoPlayBackground = true } : visuals;
    }

    private string? ResolveCachedFile(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName) || Path.GetFileName(fileName) != fileName ||
            fileName.Contains(':') || fileName is "." or "..")
            return null;
        string file = _cache.AppPath(fileName);
        return File.Exists(file) ? file : null;
    }

    private static int? Integer(JsonObject obj, string field) =>
        obj[field] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static string? Text(JsonObject obj, string field) =>
        obj[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? ReadURL(JsonObject obj, string field) =>
        obj[field] is JsonObject nested ? ValidateURL(Text(nested, "url")) : null;

    private static string? ValidateURL(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    private sealed record CoverManifest(
        string? BackgroundURL, string? VideoURL, string? LocalVideoFileName, string? LocalBackgroundFileName);
}
