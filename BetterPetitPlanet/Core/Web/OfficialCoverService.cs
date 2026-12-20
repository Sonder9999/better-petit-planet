using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.Web;

public sealed class OfficialCoverVisuals
{
    public string BackgroundUrl { get; set; } = "https://planet.mihoyo.com/_nuxt/img/bg-1.6a2cfc2.jpg";
    public string ForegroundUrl { get; set; } = "https://planet.mihoyo.com/_nuxt/img/character-foreground.0888a19.png";
    public string StarrySkyUrl { get; set; } = "https://planet.mihoyo.com/_nuxt/img/starry-sky@2x.c86a4f8.png";
    public string VideoUrl { get; set; } = string.Empty;
    public string? LocalVideoPath { get; set; }
    /// <summary>
    /// True when BackgroundUrl comes from HoYoPlay launcher API (a complete standalone key-art image
    /// that does not need the legacy 3-layer website overlay).
    /// </summary>
    public bool IsHoYoPlayBackground { get; set; }
}

internal sealed class OfficialCoverManifest
{
    public string? Source { get; set; }
    public string? BackgroundId { get; set; }
    public string? VideoUrl { get; set; }
    public string? LocalVideoFileName { get; set; }
    public string? BackgroundUrl { get; set; }
    public DateTimeOffset LastCheckedUtc { get; set; }
}

public class OfficialCoverService
{
    private const string SourceTag = "hoyoplay";
    private const string HoYoPlayBasicInfoUrl =
        "https://hyp-api.mihoyo.com/hyp/hyp-connect/api/getAllGameBasicInfo?launcher_id=jGHBHlcOq1&language=zh-cn";
    private const string TargetGameBiz = "hyg_cn";
    private const string TargetGameId = "ERYDdvf0w8";
    private const string BackgroundTypeVideo = "BACKGROUND_TYPE_VIDEO";
    private const string UserAgentString =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";
    private const long MinValidVideoBytes = 100 * 1024; // 100 KB sanity threshold

    private static readonly HttpClient _metadataClient = CreateHttpClient(TimeSpan.FromSeconds(10));
    private static readonly HttpClient _downloadClient = CreateHttpClient(TimeSpan.FromSeconds(90));

    private readonly ILogger<OfficialCoverService>? _logger;
    private readonly string _cacheDir;
    private readonly string _manifestPath;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public OfficialCoverService(ILogger<OfficialCoverService>? logger = null)
        : this(logger, Path.Combine(AppPathResolver.InstallRoot, "data", "cache", "official-cover"))
    {
    }

    internal OfficialCoverService(ILogger<OfficialCoverService>? logger, string cacheDirectory)
    {
        _logger = logger;
        _cacheDir = cacheDirectory;
        _manifestPath = Path.Combine(_cacheDir, "cover_manifest.json");
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        var client = new HttpClient(handler)
        {
            Timeout = timeout
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentString);
        return client;
    }

    /// <summary>
    /// 同步读取程序相对目录下的 HoYoPlay 本地缓存清单，启动瞬间零等待展示上次同步的 1080p 动态视频与静态主视觉。
    /// </summary>
    public OfficialCoverVisuals GetCachedVisuals()
    {
        var result = new OfficialCoverVisuals();
        var manifest = LoadManifest();
        if (manifest == null || !string.Equals(manifest.Source, SourceTag, StringComparison.OrdinalIgnoreCase))
        {
            return result;
        }

        if (!string.IsNullOrWhiteSpace(manifest.BackgroundUrl))
        {
            result.BackgroundUrl = manifest.BackgroundUrl;
            result.IsHoYoPlayBackground = true;
        }

        if (!string.IsNullOrWhiteSpace(manifest.VideoUrl))
        {
            result.VideoUrl = manifest.VideoUrl;
        }

        if (!string.IsNullOrWhiteSpace(manifest.LocalVideoFileName))
        {
            var candidate = Path.Combine(_cacheDir, Path.GetFileName(manifest.LocalVideoFileName));
            if (IsValidCachedVideo(candidate))
            {
                result.LocalVideoPath = candidate;
            }
        }

        return result;
    }

    /// <summary>
    /// 从米哈游 HoYoPlay 启动器官方 API（与 Starward 同源）获取星布谷地最新 1080p 动态背景与主视觉图，
    /// 按 URL 哈希增量缓存在程序相对目录 data/cache/official-cover 下。
    /// </summary>
    public async Task<OfficialCoverVisuals> FetchLatestCoverVisualsAsync(
        bool downloadVideo = true,
        CancellationToken cancellationToken = default)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manifest = LoadManifest() ?? new OfficialCoverManifest();
            var result = GetCachedVisuals();

            var live = await FetchHoYoPlayBackgroundAsync(cancellationToken).ConfigureAwait(false);
            if (live != null)
            {
                if (!string.IsNullOrWhiteSpace(live.BackgroundUrl))
                {
                    result.BackgroundUrl = live.BackgroundUrl;
                    result.IsHoYoPlayBackground = true;
                }

                result.VideoUrl = live.VideoUrl ?? string.Empty;
                manifest.BackgroundId = live.BackgroundId;

                if (string.IsNullOrWhiteSpace(result.VideoUrl))
                {
                    // 当前版本仅提供静态背景，无动态视频
                    result.LocalVideoPath = null;
                    manifest.LocalVideoFileName = null;
                }
            }

            if (downloadVideo && !string.IsNullOrWhiteSpace(result.VideoUrl))
            {
                var cachedPath = await EnsureVideoCachedAsync(result.VideoUrl, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(cachedPath))
                {
                    result.LocalVideoPath = cachedPath;
                    manifest.LocalVideoFileName = Path.GetFileName(cachedPath);
                }
            }

            manifest.Source = SourceTag;
            manifest.VideoUrl = result.VideoUrl;
            manifest.BackgroundUrl = result.IsHoYoPlayBackground ? result.BackgroundUrl : null;
            manifest.LastCheckedUtc = DateTimeOffset.UtcNow;
            SaveManifest(manifest);

            _logger?.LogInformation(
                "OfficialCoverService synced HoYoPlay visuals: VideoUrl={VideoUrl}, LocalVideo={LocalVideo}, Bg={Bg}",
                result.VideoUrl, result.LocalVideoPath ?? "(none)", result.BackgroundUrl);

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to fetch HoYoPlay visuals, using cached/fallback visuals.");
            return GetCachedVisuals();
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private sealed record HoYoPlayBackgroundEntry(string? BackgroundId, string? BackgroundUrl, string? VideoUrl);

    private async Task<HoYoPlayBackgroundEntry?> FetchHoYoPlayBackgroundAsync(CancellationToken cancellationToken)
    {
        var jsonText = await _metadataClient.GetStringAsync(HoYoPlayBasicInfoUrl, cancellationToken).ConfigureAwait(false);
        var root = JObject.Parse(jsonText);
        if (root["retcode"]?.Value<int>() != 0)
        {
            return null;
        }

        var list = root["data"]?["game_info_list"] as JArray;
        if (list == null)
        {
            return null;
        }

        JObject? targetGame = null;
        foreach (var item in list.OfType<JObject>())
        {
            var game = item["game"] as JObject;
            var biz = game?["biz"]?.Value<string>();
            var id = game?["id"]?.Value<string>();
            if (string.Equals(biz, TargetGameBiz, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, TargetGameId, StringComparison.OrdinalIgnoreCase))
            {
                targetGame = item;
                break;
            }
        }

        if (targetGame?["backgrounds"] is not JArray backgrounds || backgrounds.Count == 0)
        {
            return null;
        }

        // 优先选择带动态视频的背景条目，其次回退到第一条静态背景
        JObject? selected = backgrounds
            .OfType<JObject>()
            .FirstOrDefault(bg =>
                string.Equals(bg["type"]?.Value<string>(), BackgroundTypeVideo, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(bg["video"]?["url"]?.Value<string>()))
            ?? backgrounds.OfType<JObject>().FirstOrDefault();

        if (selected == null)
        {
            return null;
        }

        var bgId = selected["id"]?.Value<string>();
        var bgUrl = selected["background"]?["url"]?.Value<string>()?.Trim();
        var videoUrl = selected["video"]?["url"]?.Value<string>()?.Trim();

        return new HoYoPlayBackgroundEntry(bgId, bgUrl, videoUrl);
    }

    private async Task<string?> EnsureVideoCachedAsync(string videoUrl, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_cacheDir);

        var ext = GetNormalizedVideoExtension(videoUrl);
        var hash = ComputeShortHash(videoUrl);
        var fileName = $"hoyoplay_bg_{hash}{ext}";
        var targetPath = Path.Combine(_cacheDir, fileName);

        if (IsValidCachedVideo(targetPath))
        {
            CleanupStaleVideos(fileName);
            return targetPath;
        }

        var tempPath = targetPath + ".tmp";
        try
        {
            using var resp = await _downloadClient
                .GetAsync(videoUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger?.LogWarning("HoYoPlay cover video download returned HTTP {StatusCode}: {Url}", (int)resp.StatusCode, videoUrl);
                return null;
            }

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await remoteStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            }

            if (!IsValidCachedVideo(tempPath))
            {
                _logger?.LogWarning("Downloaded HoYoPlay cover video failed container validation: {Url}", videoUrl);
                TryDeleteFile(tempPath);
                return null;
            }

            File.Move(tempPath, targetPath, overwrite: true);
            CleanupStaleVideos(fileName);
            _logger?.LogInformation("Cached latest HoYoPlay cover video to {Path}", targetPath);
            return targetPath;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            _logger?.LogWarning(ex, "Failed to download HoYoPlay cover video from {Url}", videoUrl);
            return null;
        }
    }

    private static string GetNormalizedVideoExtension(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".webm" or ".mp4" or ".mkv")
            {
                return ext;
            }
        }
        catch
        {
            // Ignored
        }

        return ".webm";
    }

    private void CleanupStaleVideos(string keepFileName)
    {
        try
        {
            if (!Directory.Exists(_cacheDir)) return;
            foreach (var file in Directory.EnumerateFiles(_cacheDir))
            {
                var name = Path.GetFileName(file);
                bool isManagedVideo =
                    name.StartsWith("hoyoplay_bg_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("kv_bg_", StringComparison.OrdinalIgnoreCase);

                if (isManagedVideo && !string.Equals(name, keepFileName, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch
        {
            // Ignore cleanup errors (e.g. if an older file is still briefly locked by player)
        }
    }

    internal static bool IsValidCachedVideo(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MinValidVideoBytes)
                return false;

            Span<byte> header = stackalloc byte[12];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Read(header) < 8)
                return false;

            // WebM / Matroska EBML header: 0x1A 0x45 0xDF 0xA3
            bool isEbml = header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3;
            // ISO Base Media File Format (MP4): [4-byte size]['f','t','y','p']
            bool isMp4 = header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p';

            return isEbml || isMp4;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..12];
    }

    private OfficialCoverManifest? LoadManifest()
    {
        try
        {
            if (!File.Exists(_manifestPath)) return null;
            var json = File.ReadAllText(_manifestPath);
            return JsonConvert.DeserializeObject<OfficialCoverManifest>(json);
        }
        catch
        {
            return null;
        }
    }

    private void SaveManifest(OfficialCoverManifest manifest)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var tmp = _manifestPath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(manifest, Formatting.Indented));
            File.Move(tmp, _manifestPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to persist official cover manifest to {Path}", _manifestPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }
}
