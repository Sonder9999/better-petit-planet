using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Integrations.Gameta;
using BetterPetitPlanet.Integrations.Market;
using OpenCvSharp;

namespace BetterPetitPlanet.App.Infrastructure;

public sealed class RemoteImageLoader(GametaImageCacheService wiki, MarketImageCacheService market)
{
    private const int MaximumImages = 64;
    private readonly SemaphoreSlim _concurrentLoads = new(4);
    private readonly object _gate = new();
    private readonly Dictionary<(string URL, bool Market), LinkedListNode<CachedImage>> _cache = [];
    private readonly LinkedList<CachedImage> _recent = [];

    public async Task<BitmapSource?> LoadAsync(string URL, bool isMarket, CancellationToken token)
    {
        if (!Uri.TryCreate(URL, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.UserInfo.Length != 0)
            return null;
        var key = (uri.AbsoluteUri, isMarket);
        if (TryGet(key) is { } hit)
            return hit;
        await _concurrentLoads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (TryGet(key) is { } cached)
                return cached;
            string? file = isMarket
                ? await market.GetImagePathAsync(key.AbsoluteUri, token).ConfigureAwait(false)
                : await wiki.GetImagePathAsync(key.AbsoluteUri, token).ConfigureAwait(false);
            if (file is null)
                return null;
            var image = await Task.Run(() => Decode(file, 480), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (image is not null)
                Remember(key, image);
            return image;
        }
        finally { _concurrentLoads.Release(); }
    }

    internal static BitmapSource? Decode(string file, int width)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length is < 12 or > 128 * 1024 * 1024)
            return null;

        Span<byte> signature = stackalloc byte[12];
        stream.ReadExactly(signature);
        stream.Position = 0;
        if (signature[..4].SequenceEqual("RIFF"u8) && signature[8..].SequenceEqual("WEBP"u8))
            return DecodeWebP(stream, width);

        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        int sourceWidth = frame.PixelWidth, sourceHeight = frame.PixelHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0 || (long)sourceHeight * sourceWidth > 160_000_000)
            return null;
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = stream;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (sourceWidth >= sourceHeight)
            bitmap.DecodePixelWidth = Math.Min(width, sourceWidth);
        else
            bitmap.DecodePixelHeight = Math.Min(width, sourceHeight);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource? DecodeWebP(Stream stream, int width)
    {
        // Reject oversized publications before asking the native decoder to allocate pixels.
        Span<byte> header = stackalloc byte[30];
        if (stream.Length < header.Length)
            return null;
        stream.ReadExactly(header);
        var chunk = header[12..16];
        (int w, int h) = chunk switch
        {
            _ when chunk.SequenceEqual("VP8X"u8) =>
                (1 + ReadUInt24(header[24..]), 1 + ReadUInt24(header[27..])),
            _ when chunk.SequenceEqual("VP8L"u8) && header[20] == 0x2f =>
                (1 + (header[21] | (header[22] & 0x3f) << 8),
                 1 + ((header[22] >> 6) | header[23] << 2 | (header[24] & 0x0f) << 10)),
            _ when chunk.SequenceEqual("VP8 "u8) && header[23..26].SequenceEqual(new byte[] { 0x9d, 0x01, 0x2a }) =>
                (header[26] | (header[27] & 0x3f) << 8, header[28] | (header[29] & 0x3f) << 8),
            _ => (0, 0)
        };
        if (w <= 0 || h <= 0 || (long)w * h > 16_000_000)
            return null;

        stream.Position = 0;
        var encoded = new byte[checked((int)stream.Length)];
        stream.ReadExactly(encoded);
        using var decoded = Cv2.ImDecode(encoded, ImreadModes.Unchanged);
        if (decoded.Empty() || decoded.Type() != MatType.CV_8UC3 && decoded.Type() != MatType.CV_8UC4)
            return null;

        using var resized = new Mat();
        double scale = Math.Min(1, width / (double)Math.Max(decoded.Width, decoded.Height));
        var pixels = decoded;
        if (scale < 1)
        {
            Cv2.Resize(decoded, resized, new OpenCvSharp.Size(Math.Max(1, (int)(decoded.Width * scale)),
                Math.Max(1, (int)(decoded.Height * scale))), interpolation: InterpolationFlags.Area);
            pixels = resized;
        }
        var format = pixels.Channels() == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
        int stride = checked((int)pixels.Step());
        var bytes = new byte[stride * pixels.Height];
        Marshal.Copy(pixels.Data, bytes, 0, bytes.Length);
        var bitmap = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, format, null, bytes, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static int ReadUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;

    private BitmapSource? TryGet((string URL, bool Market) key)
    {
        lock (_gate)
        {
            if (!_cache.TryGetValue(key, out var node))
                return null;
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value.Source;
        }
    }

    private void Remember((string URL, bool Market) key, BitmapSource source)
    {
        lock (_gate)
        {
            if (_cache.ContainsKey(key))
                return;
            _cache.Add(key, _recent.AddFirst(new CachedImage(key, source)));
            if (_cache.Count > MaximumImages)
            {
                _cache.Remove(_recent.Last!.Value.Key);
                _recent.RemoveLast();
            }
        }
    }

    private sealed record CachedImage((string URL, bool Market) Key, BitmapSource Source);
}
