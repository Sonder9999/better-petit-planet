using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Runtime;

public sealed record RadarBaseMap(int Width, int Height, int Stride, byte[] BgraPixels, bool HasAtlas);

/// <summary>
/// Renders a north-up, dark-veiled island terrain or aligned scanned Atlas base map as raw BGRA32 pixels
/// for the live path-planning radar overlay. Keeps Automation completely free of WPF dependencies.
/// </summary>
public static class NavigationRadarRenderer
{
    private static readonly Scalar BgDark = new(24, 21, 19);
    private static readonly Scalar CellClear = new(60, 68, 56);
    private static readonly Scalar CellBuffer = new(56, 74, 78);
    private static readonly Scalar CellBeach = new(74, 96, 114);
    private static readonly Scalar CellWater = new(102, 64, 34);
    private static readonly Scalar CellDock = new(82, 92, 112);
    private static readonly Scalar CellBlocked = new(38, 36, 40);
    private static readonly Scalar StepColor = new(58, 178, 214);

    public static RadarBaseMap RenderBaseMap(INavGridProvider grid, int maxSize = 640)
    {
        ArgumentNullException.ThrowIfNull(grid);
        var spec = grid.Metadata.Spec;
        int gridW = Math.Max(1, spec.Width);
        int gridH = Math.Max(1, spec.Height);
        double scale = Math.Clamp(maxSize, 256, 1024) / (double)Math.Max(gridW, gridH);
        int w = Math.Max(1, (int)Math.Ceiling(gridW * scale));
        int h = Math.Max(1, (int)Math.Ceiling(gridH * scale));

        using var canvas = new Mat(h, w, MatType.CV_8UC3, BgDark);
        bool drewAtlas = false;
        if (grid.Metadata.Atlas is { PixelsPerCell: > 0, ImagePath: { Length: > 0 } atlasPath } meta && File.Exists(atlasPath))
        {
            using var atlas = TryReadAtlas(atlasPath);
            if (atlas is not null && !atlas.Empty())
            {
                DrawAtlasWithMeta(canvas, atlas, meta, gridW, gridH, scale);
                ApplyDarkVeil(canvas);
                drewAtlas = true;
            }
        }

        if (!drewAtlas)
        {
            int cellPx = Math.Max(1, (int)Math.Ceiling(scale));
            foreach (var cell in grid.Cells)
            {
                Scalar color = (cell.Tags & (Region.Water | Region.Ocean)) != 0
                    ? CellWater
                    : (cell.Tags & Region.Dock) != 0
                        ? CellDock
                        : (cell.Tags & Region.Beach) != 0
                            ? CellBeach
                            : cell.Surface switch
                            {
                                Surface.Clear => CellClear,
                                Surface.Buffer => CellBuffer,
                                Surface.SupportedEdge => StepColor,
                                _ => CellBlocked
                            };
                int x = (int)Math.Floor(cell.Id.Col * scale);
                int y = (int)Math.Floor(cell.Id.Row * scale);
                var rect = new Rect(x, y, cellPx, cellPx) & new Rect(0, 0, canvas.Width, canvas.Height);
                if (rect.Width > 0 && rect.Height > 0)
                    Cv2.Rectangle(canvas, rect, color, -1);
            }
        }

        return ToBgra(canvas, drewAtlas);
    }

    private static Mat? TryReadAtlas(string path)
    {
        // The optional scan can disappear or be locked after the route captured its grid.
        try
        {
            var bytes = File.ReadAllBytes(path);
            return bytes.Length == 0 ? null : Cv2.ImDecode(bytes, ImreadModes.Color);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OpenCVException)
        {
            System.Diagnostics.Trace.TraceWarning("Radar using terrain grid: {0}", error.GetType().Name);
            return null;
        }
    }

    private static void DrawAtlasWithMeta(Mat canvas, Mat atlas, Atlas meta, int gridW, int gridH, double scale)
    {
        int dstW = Math.Clamp((int)Math.Round(gridW * scale), 1, canvas.Width);
        int dstH = Math.Clamp((int)Math.Round(gridH * scale), 1, canvas.Height);
        int srcX = Math.Clamp((int)Math.Round(-meta.GridAtPixelZero.Col * meta.PixelsPerCell), 0, atlas.Width - 1);
        int srcY = Math.Clamp((int)Math.Round(-meta.GridAtPixelZero.Row * meta.PixelsPerCell), 0, atlas.Height - 1);
        int srcW = Math.Clamp((int)Math.Round(gridW * meta.PixelsPerCell), 1, atlas.Width - srcX);
        int srcH = Math.Clamp((int)Math.Round(gridH * meta.PixelsPerCell), 1, atlas.Height - srcY);

        using var crop = new Mat(atlas, new Rect(srcX, srcY, srcW, srcH));
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(dstW, dstH), 0, 0, InterpolationFlags.Area);
        using var roi = new Mat(canvas, new Rect(0, 0, dstW, dstH));
        resized.CopyTo(roi);
    }

    private static void ApplyDarkVeil(Mat canvas)
    {
        using var veil = new Mat(canvas.Size(), MatType.CV_8UC3, BgDark);
        Cv2.AddWeighted(canvas, 0.84, veil, 0.16, 0, canvas);
    }

    private static RadarBaseMap ToBgra(Mat bgr, bool hasAtlas)
    {
        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        int stride = bgra.Width * 4;
        var bytes = new byte[stride * bgra.Height];
        if (bgra.IsContinuous())
        {
            System.Runtime.InteropServices.Marshal.Copy(bgra.Data, bytes, 0, bytes.Length);
        }
        else
        {
            for (int r = 0; r < bgra.Height; r++)
                System.Runtime.InteropServices.Marshal.Copy(bgra.Ptr(r), bytes, r * stride, stride);
        }
        return new RadarBaseMap(bgra.Width, bgra.Height, stride, bytes, hasAtlas);
    }
}
