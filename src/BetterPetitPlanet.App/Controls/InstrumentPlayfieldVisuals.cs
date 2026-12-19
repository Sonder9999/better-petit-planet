using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.AutoInstrument.Skins;

namespace BetterPetitPlanet.App.Controls;

/// <summary>
/// Reference-faithful static background compositor, translucent hold beam generator,
/// flared chord sync ribbon, and pre-tinted sprite helpers for the in-app playfield preview.
/// </summary>
internal static class InstrumentPlayfieldVisuals
{
    private const double DesignWidth = 1920.0;
    private const double DesignHeight = 1080.0;

    private static readonly Brush SyncFill = FrozenBrush(Color.FromArgb(242, 255, 255, 209));
    private static readonly Brush SyncGlow = FrozenBrush(Color.FromArgb(46, 255, 255, 209));
    private static readonly Brush SyncOutline = FrozenBrush(Color.FromArgb(102, 200, 196, 148));
    private static readonly Brush SyncCore = FrozenBrush(Color.FromArgb(250, 255, 255, 255));

    public static BitmapSource ToBitmapSource(InstrumentSkinAsset asset)
    {
        byte[] buffer = asset.PremultipliedBGRA.ToArray();
        var bmp = BitmapSource.Create(asset.Width, asset.Height, 96, 96, PixelFormats.Pbgra32, null, buffer, asset.Width * 4);
        bmp.Freeze();
        return bmp;
    }

    public static BitmapSource CreateTintedBitmap(InstrumentSkinAsset asset, uint rgbColor, bool additive = false)
    {
        double tr = ((rgbColor >> 16) & 255) / 255.0;
        double tg = ((rgbColor >> 8) & 255) / 255.0;
        double tb = (rgbColor & 255) / 255.0;

        var src = asset.PremultipliedBGRA;
        byte[] tinted = new byte[src.Length];
        for (int i = 0; i < src.Length; i += 4)
        {
            tinted[i] = (byte)Math.Clamp(Math.Round(src[i] * tb), 0, 255);
            tinted[i + 1] = (byte)Math.Clamp(Math.Round(src[i + 1] * tg), 0, 255);
            tinted[i + 2] = (byte)Math.Clamp(Math.Round(src[i + 2] * tr), 0, 255);
            // In Pbgra32, alpha=0 with premultiplied RGB yields exact hardware additive blending (Src + Dst).
            tinted[i + 3] = additive ? (byte)0 : src[i + 3];
        }

        var bmp = BitmapSource.Create(asset.Width, asset.Height, 96, 96, PixelFormats.Pbgra32, null, tinted, asset.Width * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Exact 144x512 translucent gradient hold beam matching MusicHoldBeamTexture.</summary>
    public static BitmapSource CreateHoldBeamTexture(uint color)
    {
        byte r = (byte)(color >> 16), g = (byte)(color >> 8), b = (byte)color;
        byte rb = (byte)Math.Min(255, r + 55), gb = (byte)Math.Min(255, g + 55), bb = (byte)Math.Min(255, b + 55);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(VerticalGradient(
                (0, 0, r, g, b), (.12, .12, r, g, b), (.40, .24, r, g, b),
                (.75, .34, r, g, b), (.95, .40, rb, gb, bb), (1, .44, rb, gb, bb)),
                null, new Rect(10, 0, 124, 512));

            var glowPen = new Pen(VerticalGradient(
                (0, 0, r, g, b), (.30, .18, r, g, b), (.80, .50, rb, gb, bb), (1, .70, rb, gb, bb)), 8);
            glowPen.Freeze();
            var edgePen = new Pen(VerticalGradient(
                (0, .02, 255, 255, 255), (.20, .45, rb, gb, bb), (.65, .85, 235, 248, 255), (1, .98, 255, 255, 255)), 2.4);
            edgePen.Freeze();

            dc.DrawLine(glowPen, new Point(10, 0), new Point(10, 512));
            dc.DrawLine(glowPen, new Point(134, 0), new Point(134, 512));
            dc.DrawLine(edgePen, new Point(10, 0), new Point(10, 512));
            dc.DrawLine(edgePen, new Point(134, 0), new Point(134, 512));
        }

        var rtb = new RenderTargetBitmap(144, 512, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>Flared luminous chord ribbon matching MusicSyncRibbon.</summary>
    public static void DrawSyncRibbon(DrawingContext dc, double left, double right, double y, double scale, double intensity)
    {
        if (right <= left || intensity <= 0.001)
            return;

        double middle = 18.0 * scale;
        double end = 36.0 * scale;
        double flare = Math.Min(42.0 * scale, (right - left) * 0.35);

        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new Point(left, y - end / 2.0), true, true);
            path.PolyLineTo(
            [
                new(left + flare * 0.45, y - middle * 0.58), new(left + flare, y - middle / 2.0),
                new(right - flare, y - middle / 2.0), new(right - flare * 0.45, y - middle * 0.58), new(right, y - end / 2.0),
                new(right, y + end / 2.0), new(right - flare * 0.45, y + middle * 0.58), new(right - flare, y + middle / 2.0),
                new(left + flare, y + middle / 2.0), new(left + flare * 0.45, y + middle * 0.58), new(left, y + end / 2.0)
            ], true, false);
        }
        geometry.Freeze();

        var glowPen = new Pen(SyncGlow, 24.0 * scale) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        glowPen.Freeze();
        var outlinePen = new Pen(SyncOutline, 1.5 * scale);
        outlinePen.Freeze();
        var corePen = new Pen(SyncCore, 2.8 * scale) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        corePen.Freeze();

        if (intensity < 0.999)
            dc.PushOpacity(Math.Clamp(intensity, 0, 1));
        dc.DrawLine(glowPen, new Point(left, y), new Point(right, y));
        dc.DrawGeometry(SyncFill, outlinePen, geometry);
        dc.DrawLine(corePen, new Point(left + 6.0 * scale, y), new Point(right - 6.0 * scale, y));
        if (intensity < 0.999)
            dc.Pop();
    }

    public static BitmapSource[]? SliceAtlas(BitmapSource atlas, int frameSize, int columns, int frameCount)
    {
        if (frameSize <= 0 || columns <= 0 || frameCount <= 0)
            return null;
        int maxCols = atlas.PixelWidth / frameSize;
        int maxRows = atlas.PixelHeight / frameSize;
        if (columns > maxCols || (frameCount + columns - 1) / columns > maxRows)
            return null;

        var frames = new BitmapSource[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            int col = i % columns;
            int row = i / columns;
            var cropped = new CroppedBitmap(atlas, new Int32Rect(col * frameSize, row * frameSize, frameSize, frameSize));
            cropped.Freeze();
            frames[i] = cropped;
        }
        return frames;
    }

    /// <summary>
    /// Exact 1920x1080 design-space background compositor matching ReferenceBackgroundRenderer,
    /// including tiled mirroredArch wings, bottom offset, additive blending, and per-layer tint.
    /// </summary>
    public static BitmapSource RenderReferenceBackground(
        double width,
        double height,
        double layoutScale,
        InstrumentSkinReference reference,
        Func<InstrumentSkinAsset, BitmapSource> getBitmap,
        double pixelsPerDip = 1.0)
    {
        int w = Math.Clamp((int)Math.Ceiling(width * Math.Clamp(pixelsPerDip, 0.5, 2.0)), 1, 2560);
        int h = Math.Clamp((int)Math.Ceiling(height * Math.Clamp(pixelsPerDip, 0.5, 2.0)), 1, 1440);
        byte[] back = new byte[checked(w * h * 4)];
        uint backdrop = reference.Definition.Backdrop;
        for (int p = 0; p < back.Length; p += 4)
        {
            back[p] = (byte)backdrop;
            back[p + 1] = (byte)(backdrop >> 8);
            back[p + 2] = (byte)(backdrop >> 16);
            back[p + 3] = 255;
        }

        byte[] front = new byte[back.Length];
        var capture = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(capture, BitmapScalingMode.Linear);
        var scratch = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);

        foreach (var layer in reference.Definition.Background)
        {
            if (layer.Alpha <= 0)
                continue;
            foreach (var sprite in BuildSprites(reference, layer, layoutScale))
            {
                if (!sprite.Bounds.IntersectsWith(new Rect(0, 0, DesignWidth, DesignHeight)))
                    continue;
                using (var dc = capture.RenderOpen())
                {
                    dc.PushTransform(new ScaleTransform(w / DesignWidth, h / DesignHeight));
                    if (sprite.MirrorX)
                        dc.PushTransform(new ScaleTransform(-1, 1, sprite.Bounds.X + sprite.Bounds.Width / 2.0, 0));
                    dc.DrawImage(getBitmap(sprite.Asset), sprite.Bounds);
                    if (sprite.MirrorX)
                        dc.Pop();
                    dc.Pop();
                }
                scratch.Clear();
                scratch.Render(capture);
                scratch.CopyPixels(front, w * 4, 0);
                BlendSrgb(back, front, layer.Blend == "add", Math.Clamp(layer.Alpha, 0, 1), layer.Tint);
            }
        }

        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, back, w * 4);
        result.Freeze();
        return result;
    }

    private readonly record struct BackgroundSprite(InstrumentSkinAsset Asset, Rect Bounds, bool MirrorX = false);

    private static IEnumerable<BackgroundSprite> BuildSprites(
        InstrumentSkinReference reference, ReferenceBackgroundLayer layer, double layoutScale)
    {
        if (!reference.Assets.TryGetValue(layer.URL, out var asset))
            yield break;

        var fit = layer.Fit;
        double scale = fit.Scale * layoutScale;
        double w = asset.SourceWidth * scale;
        double h = asset.SourceHeight * scale;
        double bottomOffset = fit.BottomOffsetPx * layoutScale;
        double bottom = DesignHeight + bottomOffset;

        switch (fit.Kind)
        {
            case "stretch":
                yield return new(asset, new Rect(0, 0, DesignWidth, DesignHeight));
                break;
            case "bottomBand":
                yield return new(asset, new Rect(0, DesignHeight * fit.TopRatio, DesignWidth, DesignHeight * (1.0 - fit.TopRatio)));
                break;
            case "center":
                double cy = fit.YAnchor == "center"
                    ? (DesignHeight - h) / 2.0 + bottomOffset
                    : bottom - h;
                yield return new(asset, new Rect((DesignWidth - w) / 2.0, cy, w, h));
                break;
            case "tile":
                if (w <= 0 || h <= 0)
                    yield break;
                double phase = ((DesignWidth - w) / 2.0) % w;
                for (double x = phase - w; x < DesignWidth; x += w)
                    yield return new(asset, new Rect(x, bottom - h, w, h));
                break;
            case "mirroredArch":
                if (fit.WingURL is null || !reference.Assets.TryGetValue(fit.WingURL, out var wing))
                    yield break;
                double wingW = wing.SourceWidth * scale;
                double wingH = wing.SourceHeight * scale;
                if (wingW <= 0 || wingH <= 0)
                    yield break;
                yield return new(asset, new Rect(DesignWidth / 2.0 - w, bottom - h, w, h), false);
                yield return new(asset, new Rect(DesignWidth / 2.0, bottom - h, w, h), true);
                for (double x = DesignWidth / 2.0 - w; x > 0; x -= wingW)
                    yield return new(wing, new Rect(x - wingW, bottom - wingH, wingW, wingH), false);
                for (double x = DesignWidth / 2.0 + w; x < DesignWidth; x += wingW)
                    yield return new(wing, new Rect(x, bottom - wingH, wingW, wingH), true);
                break;
            case "symmetricPair":
                double edge = fit.EdgeOffsetPx * layoutScale;
                double? centerOffset = fit.CenterOffsetPx.HasValue ? fit.CenterOffsetPx.Value * layoutScale : null;
                double top = fit.TopOffsetPx * layoutScale;
                double y = fit.YAnchor == "top" ? top : bottom - h;
                double leftX = centerOffset.HasValue ? DesignWidth / 2.0 - centerOffset.Value - w : edge;
                yield return new(asset, new Rect(leftX, y, w, h), false);
                bool mirror = string.IsNullOrEmpty(fit.RightURL);
                var right = !mirror && reference.Assets.TryGetValue(fit.RightURL!, out var explicitRight) ? explicitRight : asset;
                double rw = right.SourceWidth * scale;
                double rh = right.SourceHeight * scale;
                double rightX = centerOffset.HasValue ? DesignWidth / 2.0 + centerOffset.Value : DesignWidth - edge - rw;
                double rightY = mirror ? y : (fit.YAnchor == "top" ? top : bottom - rh);
                yield return new(right, new Rect(rightX, rightY, rw, rh), mirror);
                break;
        }
    }

    private static void BlendSrgb(byte[] back, byte[] front, bool additive, double opacity, uint tint)
    {
        double cb = (tint & 255) / 255.0;
        double cg = ((tint >> 8) & 255) / 255.0;
        double cr = ((tint >> 16) & 255) / 255.0;
        for (int p = 0; p < back.Length; p += 4)
        {
            double fa = front[p + 3] / 255.0 * opacity;
            double retained = additive ? 1.0 : 1.0 - fa;
            back[p] = ClampByte(front[p] * opacity * cb + back[p] * retained);
            back[p + 1] = ClampByte(front[p + 1] * opacity * cg + back[p + 1] * retained);
            back[p + 2] = ClampByte(front[p + 2] * opacity * cr + back[p + 2] * retained);
            back[p + 3] = ClampByte(front[p + 3] * opacity + back[p + 3] * retained);
        }
    }

    private static byte ClampByte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    private static Brush VerticalGradient(params (double Pos, double Alpha, byte R, byte G, byte B)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 512),
            MappingMode = BrushMappingMode.Absolute
        };
        foreach (var (pos, alpha, r, g, b) in stops)
            brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha * 255), r, g, b), pos));
        brush.Freeze();
        return brush;
    }

    private static Brush FrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
