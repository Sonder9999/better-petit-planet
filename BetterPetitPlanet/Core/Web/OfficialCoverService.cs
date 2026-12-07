using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterPetitPlanet.Core.Web;

public sealed class OfficialCoverVisuals
{
    public string BackgroundUrl { get; set; } = "https://planet.mihoyo.com/_nuxt/img/bg-1.6a2cfc2.jpg";
    public string ForegroundUrl { get; set; } = "https://planet.mihoyo.com/_nuxt/img/character-foreground.0888a19.png";
    public string StarrySkyUrl { get; set; } = "https://planet.mihoyo.com/_nuxt/img/starry-sky@2x.c86a4f8.png";
    public string VideoUrl { get; set; } = string.Empty;
    public string? LocalVideoPath { get; set; }
    public string Mi18nJsonUrl { get; set; } = string.Empty;
}

internal sealed class OfficialCoverManifest
{
    public string? HtmlETag { get; set; }
    public string? Mi18nJsonUrl { get; set; }
    public string? VideoKey { get; set; }
    public string? VideoUrl { get; set; }
    public string? LocalVideoFileName { get; set; }
    public string? BackgroundUrl { get; set; }
    public string? ForegroundUrl { get; set; }
    public string? StarrySkyUrl { get; set; }
    public DateTimeOffset LastCheckedUtc { get; set; }
}

public class OfficialCoverService
{
    private const string OfficialBaseUrl = "https://planet.mihoyo.com";
    private const string DefaultVideoKey = "kv-background-video";
    private const string UserAgentString = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";
    private const long MinValidVideoBytes = 100 * 1024; // 100 KB sanity threshold

    private static readonly HttpClient _metadataClient = CreateHttpClient(TimeSpan.FromSeconds(10));
    private static readonly HttpClient _downloadClient = CreateHttpClient(TimeSpan.FromSeconds(90));

    private readonly ILogger<OfficialCoverService>? _logger;
    private readonly string _cacheDir;
    private readonly string _manifestPath;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public OfficialCoverService(ILogger<OfficialCoverService>? logger = null)
        : this(logger, Path.Combine(AppContext.BaseDirectory, "data", "cache", "official-cover"))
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
    /// 同步读取程序相对目录下的本地缓存清单，用于启动瞬间零等待展示上次同步的动态视频与静态图。
    /// </summary>
    public OfficialCoverVisuals GetCachedVisuals()
    {
        var result = new OfficialCoverVisuals();
        var manifest = LoadManifest();
        if (manifest == null)
        {
            return result;
        }

        if (!string.IsNullOrWhiteSpace(manifest.BackgroundUrl))
            result.BackgroundUrl = manifest.BackgroundUrl;
        if (!string.IsNullOrWhiteSpace(manifest.ForegroundUrl))
            result.ForegroundUrl = manifest.ForegroundUrl;
        if (!string.IsNullOrWhiteSpace(manifest.StarrySkyUrl))
            result.StarrySkyUrl = manifest.StarrySkyUrl;
        if (!string.IsNullOrWhiteSpace(manifest.VideoUrl))
            result.VideoUrl = manifest.VideoUrl;
        if (!string.IsNullOrWhiteSpace(manifest.Mi18nJsonUrl))
            result.Mi18nJsonUrl = manifest.Mi18nJsonUrl;

        if (!string.IsNullOrWhiteSpace(manifest.LocalVideoFileName))
        {
            var candidate = Path.Combine(_cacheDir, Path.GetFileName(manifest.LocalVideoFileName));
            if (IsValidCachedMp4(candidate))
            {
                result.LocalVideoPath = candidate;
            }
        }

        return result;
    }

    /// <summary>
    /// 动态追随官网首页最新主视觉（静态图 + mi18n 动态背景视频）。
    /// 不硬编码任何 Nuxt 哈希或 mi18n 项目 ID；视频按 URL 哈希缓存在程序相对目录 data/cache/official-cover 下。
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

            string? mi18nJsonUrl = manifest.Mi18nJsonUrl;
            string videoKey = string.IsNullOrWhiteSpace(manifest.VideoKey) ? DefaultVideoKey : manifest.VideoKey;

            // Step 1: 请求官网 /home（带 ETag 条件请求，HTML 未更新时跳过下载大体积 Nuxt JS）
            using var htmlReq = new HttpRequestMessage(HttpMethod.Get, $"{OfficialBaseUrl}/home");
            if (!string.IsNullOrWhiteSpace(manifest.HtmlETag) && !string.IsNullOrWhiteSpace(mi18nJsonUrl))
            {
                if (EntityTagHeaderValue.TryParse(manifest.HtmlETag, out var etag))
                {
                    htmlReq.Headers.IfNoneMatch.Add(etag);
                }
            }

            using var htmlResp = await _metadataClient.SendAsync(htmlReq, cancellationToken).ConfigureAwait(false);

            if (htmlResp.StatusCode == HttpStatusCode.NotModified)
            {
                _logger?.LogDebug("Official homepage HTML unchanged (304 Not Modified), reusing cached mi18n endpoint.");
            }
            else if (htmlResp.IsSuccessStatusCode)
            {
                if (htmlResp.Headers.ETag != null)
                {
                    manifest.HtmlETag = htmlResp.Headers.ETag.ToString();
                }

                var html = await htmlResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var parsed = await ParseNuxtScriptsAsync(html, result, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(parsed.Mi18nJsonUrl))
                {
                    mi18nJsonUrl = parsed.Mi18nJsonUrl;
                }
                if (!string.IsNullOrWhiteSpace(parsed.VideoKey))
                {
                    videoKey = parsed.VideoKey;
                }
            }

            // Step 2: 拉取轻量级 mi18n 配置 JSON，获取最新 kv-background-video 链接
            if (!string.IsNullOrWhiteSpace(mi18nJsonUrl))
            {
                result.Mi18nJsonUrl = mi18nJsonUrl;
                var liveVideoUrl = await FetchVideoUrlFromMi18nAsync(mi18nJsonUrl, videoKey, cancellationToken).ConfigureAwait(false);
                if (liveVideoUrl != null)
                {
                    result.VideoUrl = liveVideoUrl;
                    if (string.IsNullOrWhiteSpace(liveVideoUrl))
                    {
                        // 官网主动下线了动态背景视频，回退到静态图
                        result.LocalVideoPath = null;
                        manifest.LocalVideoFileName = null;
                    }
                }
            }

            // Step 3: 若存在动态视频地址且启用了下载，则按 URL 哈希增量缓存到程序相对目录
            if (downloadVideo && !string.IsNullOrWhiteSpace(result.VideoUrl))
            {
                var cachedPath = await EnsureVideoCachedAsync(result.VideoUrl, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(cachedPath))
                {
                    result.LocalVideoPath = cachedPath;
                    manifest.LocalVideoFileName = Path.GetFileName(cachedPath);
                }
            }

            // Step 4: 持久化最新清单（仅存相对文件名，移动整个程序目录后缓存依然有效）
            manifest.Mi18nJsonUrl = mi18nJsonUrl;
            manifest.VideoKey = videoKey;
            manifest.VideoUrl = result.VideoUrl;
            manifest.BackgroundUrl = result.BackgroundUrl;
            manifest.ForegroundUrl = result.ForegroundUrl;
            manifest.StarrySkyUrl = result.StarrySkyUrl;
            manifest.LastCheckedUtc = DateTimeOffset.UtcNow;
            SaveManifest(manifest);

            _logger?.LogInformation(
                "OfficialCoverService synced live visuals: VideoUrl={VideoUrl}, LocalVideo={LocalVideo}, Bg={Bg}",
                result.VideoUrl, result.LocalVideoPath ?? "(none)", result.BackgroundUrl);

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to resolve live visuals from official website, using cached/fallback visuals.");
            return GetCachedVisuals();
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<(string? Mi18nJsonUrl, string? VideoKey)> ParseNuxtScriptsAsync(
        string html,
        OfficialCoverVisuals result,
        CancellationToken cancellationToken)
    {
        var scriptMatches = Regex.Matches(html, @"<script src=""(/_nuxt/[^""]+\.js)""");
        if (scriptMatches.Count == 0)
        {
            return (null, null);
        }

        var chunkMap = new Dictionary<int, string>();
        var homeChunkIds = new List<int>();
        string? mi18nProjectId = null;
        string? mi18nBizKey = null;
        string? mi18nBaseUrl = null;

        foreach (Match sm in scriptMatches)
        {
            var scriptPath = sm.Groups[1].Value;
            var scriptUrl = $"{OfficialBaseUrl}{scriptPath}";
            string scriptContent;
            try
            {
                scriptContent = await _metadataClient.GetStringAsync(scriptUrl, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                continue;
            }

            // 1. 解析 Nuxt chunk 映射字典 {0:"hash0", 1:"hash1", ...}
            var mapMatch = Regex.Match(scriptContent, @"\{(\d+:""[a-f0-9]+""(?:,\d+:""[a-f0-9]+"")*)\}");
            if (mapMatch.Success)
            {
                foreach (Match pair in Regex.Matches(mapMatch.Groups[1].Value, @"(\d+):""([a-f0-9]+)"""))
                {
                    if (int.TryParse(pair.Groups[1].Value, out var cid))
                    {
                        chunkMap[cid] = pair.Groups[2].Value;
                    }
                }
            }

            // 2. 解析 /home 路由分块 ID 清单
            var homeMatch = Regex.Match(scriptContent, @"path:""/home""[^}]*Promise\.all\(\[([^\]]+)\]\)");
            if (!homeMatch.Success)
            {
                homeMatch = Regex.Match(scriptContent, @"Promise\.all\(\[([^\]]+)\]\)[^}]*name:""home""");
            }
            if (homeMatch.Success)
            {
                foreach (Match em in Regex.Matches(homeMatch.Groups[1].Value, @"\.e\((\d+)\)"))
                {
                    if (int.TryParse(em.Groups[1].Value, out var id) && !homeChunkIds.Contains(id))
                    {
                        homeChunkIds.Add(id);
                    }
                }
            }

            // 3. 动态提取 mi18n 根域名（如 https://webstatic.mihoyo.com/admin/mi18n）
            if (mi18nBaseUrl == null)
            {
                var baseMatch = Regex.Match(scriptContent, @"prd:""(https://[^""]+/admin/mi18n)""");
                if (baseMatch.Success)
                {
                    mi18nBaseUrl = baseMatch.Groups[1].Value.TrimEnd('/');
                }
            }

            // 4. 动态提取当前版本的 mi18n projectId 与 bizKey（如 r="m20260717hy2gujnke8",o="hyg_cn"）
            if (mi18nProjectId == null)
            {
                var idPairMatch = Regex.Match(
                    scriptContent,
                    @"""(m20\d{6}[a-z0-9]{6,})""\s*,\s*[a-zA-Z_$][\w$]*\s*=\s*""([a-z0-9_]{3,24})""");
                if (idPairMatch.Success)
                {
                    mi18nProjectId = idPairMatch.Groups[1].Value;
                    mi18nBizKey = idPairMatch.Groups[2].Value;
                }
                else
                {
                    var idOnlyMatch = Regex.Match(scriptContent, @"""(m20\d{6}[a-z0-9]{6,})""");
                    if (idOnlyMatch.Success)
                    {
                        mi18nProjectId = idOnlyMatch.Groups[1].Value;
                        mi18nBizKey ??= "hyg_cn";
                    }
                }
            }
        }

        // 5. 解析 /home chunk 中的静态兜底图和动态视频字段名
        string? videoKey = null;
        foreach (var cid in homeChunkIds)
        {
            if (!chunkMap.TryGetValue(cid, out var hash)) continue;

            string chunkContent;
            try
            {
                var chunkUrl = $"{OfficialBaseUrl}/_nuxt/{hash}.js";
                chunkContent = await _metadataClient.GetStringAsync(chunkUrl, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                continue;
            }

            var mBg = Regex.Match(chunkContent, @"img/(bg-[^""'\s]+\.(?:jpg|png|webp))");
            if (mBg.Success)
                result.BackgroundUrl = $"{OfficialBaseUrl}/_nuxt/img/{mBg.Groups[1].Value}";

            var mFg = Regex.Match(chunkContent, @"img/(character-foreground[^""'\s]+\.(?:jpg|png|webp))");
            if (mFg.Success)
                result.ForegroundUrl = $"{OfficialBaseUrl}/_nuxt/img/{mFg.Groups[1].Value}";

            var mSky = Regex.Match(chunkContent, @"img/(starry-sky[^""'\s]+\.(?:jpg|png|webp))");
            if (mSky.Success)
                result.StarrySkyUrl = $"{OfficialBaseUrl}/_nuxt/img/{mSky.Groups[1].Value}";

            if (videoKey == null)
            {
                var mVideoKey = Regex.Match(chunkContent, @"""(kv-[a-z0-9_-]*video[a-z0-9_-]*)""");
                if (mVideoKey.Success)
                {
                    videoKey = mVideoKey.Groups[1].Value;
                }
            }
        }

        string? mi18nJsonUrl = null;
        if (!string.IsNullOrWhiteSpace(mi18nProjectId))
        {
            var baseUrl = mi18nBaseUrl ?? "https://webstatic.mihoyo.com/admin/mi18n";
            var biz = string.IsNullOrWhiteSpace(mi18nBizKey) ? "hyg_cn" : mi18nBizKey;
            mi18nJsonUrl = $"{baseUrl}/{biz}/{mi18nProjectId}/{mi18nProjectId}-zh-cn.json";
        }

        return (mi18nJsonUrl, videoKey);
    }

    private async Task<string?> FetchVideoUrlFromMi18nAsync(
        string mi18nJsonUrl,
        string videoKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var jsonText = await _metadataClient.GetStringAsync(mi18nJsonUrl, cancellationToken).ConfigureAwait(false);
            var obj = JObject.Parse(jsonText);

            if (obj.TryGetValue(videoKey, StringComparison.OrdinalIgnoreCase, out var exactToken))
            {
                return (exactToken.Value<string>() ?? string.Empty).Trim();
            }

            // 若未来字段名微调，兜底查找键名同时包含 background/bg 与 video 且指向 mp4 的字段
            foreach (var prop in obj.Properties())
            {
                var val = prop.Value.Type == JTokenType.String ? (prop.Value.Value<string>() ?? string.Empty).Trim() : string.Empty;
                if (!val.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    !val.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = prop.Name.ToLowerInvariant();
                if ((key.Contains("background") || key.Contains("bg")) && (key.Contains("kv") || key.Contains("video")))
                {
                    return val;
                }
            }

            return string.Empty;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to fetch mi18n JSON from {Url}", mi18nJsonUrl);
            return null;
        }
    }

    private async Task<string?> EnsureVideoCachedAsync(string videoUrl, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_cacheDir);

        var hash = ComputeShortHash(videoUrl);
        var fileName = $"kv_bg_{hash}.mp4";
        var targetPath = Path.Combine(_cacheDir, fileName);

        if (IsValidCachedMp4(targetPath))
        {
            CleanupStaleVideos(fileName);
            return targetPath;
        }

        var tempPath = targetPath + ".tmp";
        try
        {
            using var resp = await _downloadClient.GetAsync(videoUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Official cover video download returned HTTP {StatusCode}: {Url}", (int)resp.StatusCode, videoUrl);
                return null;
            }

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await remoteStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            }

            if (!IsValidCachedMp4(tempPath))
            {
                _logger?.LogWarning("Downloaded official cover video failed MP4 validation: {Url}", videoUrl);
                TryDeleteFile(tempPath);
                return null;
            }

            File.Move(tempPath, targetPath, overwrite: true);
            CleanupStaleVideos(fileName);
            _logger?.LogInformation("Cached latest official cover video to {Path}", targetPath);
            return targetPath;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            _logger?.LogWarning(ex, "Failed to download official cover video from {Url}", videoUrl);
            return null;
        }
    }

    private void CleanupStaleVideos(string keepFileName)
    {
        try
        {
            if (!Directory.Exists(_cacheDir)) return;
            foreach (var file in Directory.EnumerateFiles(_cacheDir, "kv_bg_*.mp4"))
            {
                if (!string.Equals(Path.GetFileName(file), keepFileName, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch
        {
            // Ignore cleanup errors (e.g. if an older file is still briefly locked by MediaElement)
        }
    }

    private static bool IsValidCachedMp4(string path)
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

            // Standard ISO Base Media File Format (MP4) starts with [4-byte size]['f','t','y','p']
            return header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p';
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
