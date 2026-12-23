using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BetterPetitPlanet.AutoInstrument.Skins;

public sealed class InstrumentSkinAssetCache(InstrumentSkinResourceLimits limits)
{
    private readonly object _gate = new();
    private readonly Dictionary<CacheKey, WeakReference<InstrumentSkinAsset>> _images = [];

    internal InstrumentSkinAsset Decode(string path, string? hash, Size maximum, CancellationToken token)
    {
        var key = new CacheKey(path, hash, maximum);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_images.TryGetValue(key, out var reference) && reference.TryGetTarget(out var cached))
                return cached;

            long liveBytes = 0;
            foreach (var (entry, weak) in _images.ToArray())
            {
                if (weak.TryGetTarget(out var live))
                    liveBytes += (long)live.Width * live.Height * 4;
                else
                    _images.Remove(entry);
            }

            using var stream = InstrumentSkinPackageValidator.OpenRead(path);
            if (stream.Length > limits.MaxImageBytes)
                throw new InvalidDataException("AutoInstrument.Skin.ImageSizeExceeded");
            if (hash is not null)
                InstrumentSkinPackageValidator.ValidateHash(stream, hash, token);
            var header = InstrumentSkinImageHeader.Read(stream, Path.GetExtension(path), limits);
            if ((long)header.Width * header.Height > limits.MaxTotalImagePixels)
                throw new InvalidDataException("AutoInstrument.Skin.ImageDimensionsExceeded");

            double scale = Math.Min(1, Math.Min((double)maximum.Width / header.Width, (double)maximum.Height / header.Height));
            int width = Math.Max(1, (int)Math.Round(header.Width * scale));
            int height = Math.Max(1, (int)Math.Round(header.Height * scale));
            long bytes = (long)width * height * 4;
            long sourceBytes = (long)header.Width * header.Height * 4;
            if (_images.Count >= limits.MaxDecodedAssets ||
                sourceBytes > limits.MaxDecodedBytes ||
                bytes > limits.MaxDecodedBytes - liveBytes)
                throw new InvalidOperationException("AutoInstrument.Skin.DecodeBudgetExceeded");

            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (image.Width != header.Width || image.Height != header.Height)
                throw new InvalidDataException("AutoInstrument.Skin.ImageDimensionsMismatch");

            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(image, new Rectangle(0, 0, width, height), 0, 0,
                    image.Width, image.Height, GraphicsUnit.Pixel);
            }

            var pixels = new byte[checked((int)bytes)];
            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                for (int row = 0; row < height; row++)
                    Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * width * 4, width * 4);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            token.ThrowIfCancellationRequested();
            var result = new InstrumentSkinAsset(width, height, header.Width, header.Height, pixels);
            _images[key] = new(result);
            return result;
        }
    }

    private readonly record struct CacheKey(string Path, string? Hash, Size Maximum);
}
