using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.Market;

/// <summary>
/// 远端市集图标与头像缓存服务（直接请求米哈游 CDN 资源并做内存+本地轻量缓存，避免重复拉取）。
/// </summary>
public sealed class MarketImageCacheService : IDisposable
{
    private const string UserAgentString =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private readonly string _cacheDir;
    private readonly ILogger<MarketImageCacheService>? _logger;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, BitmapImage?> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<BitmapImage?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public MarketImageCacheService(ILogger<MarketImageCacheService>? logger = null)
        : this(Path.Combine(AppPathResolver.InstallRoot, "data", "cache", "market-icons"), logger)
    {
    }

    internal MarketImageCacheService(string cacheDir, ILogger<MarketImageCacheService>? logger = null)
    {
        _cacheDir = cacheDir;
        _logger = logger;

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentString);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://act.mihoyo.com/");
    }

    public BitmapImage? TryGetCached(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return _memoryCache.TryGetValue(url, out var img) ? img : null;
    }

    public Task<BitmapImage?> GetImageAsync(string? url, int decodePixelWidth = 64, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Task.FromResult<BitmapImage?>(null);
        }

        if (_memoryCache.TryGetValue(url, out var cached))
        {
            return Task.FromResult(cached);
        }

        return _inFlight.GetOrAdd(url, key => LoadImageInternalAsync(key, decodePixelWidth, cancellationToken));
    }

    private async Task<BitmapImage?> LoadImageInternalAsync(string url, int decodePixelWidth, CancellationToken cancellationToken)
    {
        try
        {
            string localPath = GetDiskCachePath(url);
            byte[]? bytes = null;

            if (File.Exists(localPath))
            {
                bytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    if (bytes.Length > 0)
                    {
                        try
                        {
                            Directory.CreateDirectory(_cacheDir);
                            await File.WriteAllBytesAsync(localPath, bytes, cancellationToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            // 本地磁盘缓存失败不影响内存渲染
                        }
                    }
                }
            }

            if (bytes == null || bytes.Length == 0)
            {
                return null;
            }

            var bitmap = DecodeFrozenBitmap(bytes, decodePixelWidth);
            if (bitmap != null)
            {
                _memoryCache[url] = bitmap;
            }

            return bitmap;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "加载远端市集图标失败: {Url}", url);
            return null;
        }
        finally
        {
            _inFlight.TryRemove(url, out _);
        }
    }

    private static BitmapImage? DecodeFrozenBitmap(byte[] bytes, int decodePixelWidth)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0)
            {
                bmp.DecodePixelWidth = decodePixelWidth;
            }
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private string GetDiskCachePath(string url)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        string hex = Convert.ToHexString(hash)[..20].ToLowerInvariant();
        string ext = ".png";
        try
        {
            var uri = new Uri(url);
            string urlExt = Path.GetExtension(uri.AbsolutePath);
            if (urlExt is ".png" or ".jpg" or ".jpeg" or ".webp")
            {
                ext = urlExt;
            }
        }
        catch
        {
            // ignore
        }

        return Path.Combine(_cacheDir, $"{hex}{ext}");
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
