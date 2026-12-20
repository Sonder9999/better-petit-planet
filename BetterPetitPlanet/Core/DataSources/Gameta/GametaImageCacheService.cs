using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

/// <summary>
/// Gameta 远端美术资源加载与磁盘/内存缓存服务。
/// 优先使用 OpenCvSharp 解码 WebP（含 Alpha 透明通道），确保全版本 Windows 100% 稳定显示。
/// </summary>
public sealed class GametaImageCacheService : IDisposable
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly string _cacheDir;
    private readonly ILogger<GametaImageCacheService>? _logger;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _decodeGate = new(2, 2);
    private readonly SemaphoreSlim _downloadGate = new(6, 6);
    private readonly ConcurrentDictionary<string, BitmapSource?> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<BitmapSource?>>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public static GametaImageCacheService? Current { get; private set; }

    public GametaImageCacheService(ILogger<GametaImageCacheService>? logger = null)
        : this(Path.Combine(AppPathResolver.InstallRoot, "data", "cache", "gameta-images"), logger)
    {
    }

    internal GametaImageCacheService(string cacheDir, ILogger<GametaImageCacheService>? logger = null)
    {
        _cacheDir = cacheDir;
        _logger = logger;

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(18)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://gameta.gg/petit-planet/zh-hans/");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/webp,image/png,image/*,*/*;q=0.8");

        Current = this;
    }

    public BitmapSource? TryGetCached(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return _memoryCache.TryGetValue(NormalizeUrl(url), out var img) ? img : null;
    }

    public Task<BitmapSource?> GetImageAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Task.FromResult<BitmapSource?>(null);
        }

        string normalized = NormalizeUrl(url);
        if (_memoryCache.TryGetValue(normalized, out var cached) && cached is not null)
        {
            return Task.FromResult<BitmapSource?>(cached);
        }

        return _inFlight.GetOrAdd(normalized, key =>
            new Lazy<Task<BitmapSource?>>(() => Task.Run(() => LoadImageInternalAsync(key, ct)))).Value;
    }

    private async Task<BitmapSource?> LoadImageInternalAsync(string url, CancellationToken ct)
    {
        try
        {
            string localPath = GetDiskCachePath(url);
            byte[]? bytes = null;

            if (File.Exists(localPath))
            {
                bytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
                if (bytes.Length == 0)
                {
                    bytes = null;
                }
            }

            if (bytes is null)
            {
                await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    bytes = await DownloadWithRetryAsync(url, ct).ConfigureAwait(false);
                }
                finally
                {
                    _downloadGate.Release();
                }

                if (bytes is { Length: > 0 })
                {
                    try
                    {
                        Directory.CreateDirectory(_cacheDir);
                        await File.WriteAllBytesAsync(localPath, bytes, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略本地磁盘缓存写入异常
                    }
                }
            }

            if (bytes is null || bytes.Length == 0)
            {
                return null;
            }

            await _decodeGate.WaitAsync(ct).ConfigureAwait(false);
            BitmapSource? bitmap;
            try { bitmap = DecodeFrozenBitmap(bytes); }
            finally { _decodeGate.Release(); }
            if (bitmap is not null)
            {
                _memoryCache[url] = bitmap;
            }

            return bitmap;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "加载 Gameta 远端图片失败: {Url}", url);
            return null;
        }
        finally
        {
            _inFlight.TryRemove(url, out _);
        }
    }

    private async Task<byte[]?> DownloadWithRetryAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var resp = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                }

                if (resp.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (attempt == 2) return null;
                await Task.Delay(250 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static BitmapSource? DecodeFrozenBitmap(byte[] bytes)
    {
        // 1. 优先用 OpenCvSharp 解码（完整支持 WebP/PNG/JPG 及其 Alpha 通道）
        try
        {
            using Mat mat = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
            if (!mat.Empty() && mat.Width > 0 && mat.Height > 0)
            {
                using Mat bgra = new();
                if (mat.Channels() == 4)
                {
                    mat.CopyTo(bgra);
                }
                else if (mat.Channels() == 3)
                {
                    Cv2.CvtColor(mat, bgra, ColorConversionCodes.BGR2BGRA);
                }
                else if (mat.Channels() == 1)
                {
                    Cv2.CvtColor(mat, bgra, ColorConversionCodes.GRAY2BGRA);
                }
                else
                {
                    mat.CopyTo(bgra);
                }

                if (bgra.Channels() == 4)
                {
                    int width = bgra.Width;
                    int height = bgra.Height;
                    int stride = width * 4;
                    byte[] pixels = new byte[stride * height];
                    Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);

                    var bmp = BitmapSource.Create(
                        width,
                        height,
                        96,
                        96,
                        PixelFormats.Bgra32,
                        null,
                        pixels,
                        stride);
                    bmp.Freeze();
                    return bmp;
                }
            }
        }
        catch
        {
            // 回退至 WPF BitmapImage
        }

        // 2. 回退 WPF 原生解码器
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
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

    private static string NormalizeUrl(string url)
    {
        string trimmed = url.Trim().Replace("&amp;", "&", StringComparison.Ordinal);
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return "https://gameta.gg" + (trimmed.StartsWith('/') ? trimmed : "/" + trimmed);
    }

    private string GetDiskCachePath(string url)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        string name = Convert.ToHexString(hash)[..24].ToLowerInvariant();
        return Path.Combine(_cacheDir, name + ".img");
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        _downloadGate.Dispose();
        _decodeGate.Dispose();
    }
}
