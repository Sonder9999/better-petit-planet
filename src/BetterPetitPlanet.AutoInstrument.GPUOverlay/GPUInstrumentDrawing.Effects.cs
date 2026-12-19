using System.Numerics;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Skins;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using PixelFormat = Vortice.DCommon.PixelFormat;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

internal sealed partial class GPUInstrumentDrawing
{
    private const float DesignWidth = 1920f;
    private const float DesignHeight = 1080f;

    private void DrawBackground(RawRectF bounds, InstrumentPlayfieldGeometry geometry, InstrumentSkin skin,
        float layoutScale, float backgroundOpacity)
    {
        _context.PushAxisAlignedClip(bounds, AntialiasMode.Aliased);
        try
        {
            _context.FillRectangle(bounds, Brush(skin.Palette.Background, backgroundOpacity));
            if (skin.Reference is { } reference)
            {
                foreach (var layer in reference.Definition.Background)
                    DrawReferenceBackground(bounds, reference, layer, layoutScale, backgroundOpacity);
            }
            else
            {
                float alpha = 0.65f * backgroundOpacity;
                DrawBitmap(skin.GetTexture(InstrumentSkinTexture.Background), bounds, alpha);
                DrawBitmap(skin.GetTexture(InstrumentSkinTexture.BackgroundGradient), bounds, alpha);
                DrawBitmap(skin.GetTexture(InstrumentSkinTexture.BackgroundArch),
                    new(bounds.Left + geometry.LaneSpacing, bounds.Top, bounds.Right - geometry.LaneSpacing, bounds.Bottom), alpha);
                if (skin.GetTexture(InstrumentSkinTexture.BackgroundWing) is { } wing)
                {
                    DrawBitmap(wing, new(bounds.Left, bounds.Top, bounds.Left + geometry.LaneSpacing, bounds.Bottom), alpha);
                    DrawMirrored(wing, new(bounds.Right - geometry.LaneSpacing, bounds.Top, bounds.Right, bounds.Bottom), alpha);
                }
            }
        }
        finally
        {
            _context.PopAxisAlignedClip();
        }
    }

    /// <summary>Exact 1920x1080 design-space background assembly matching ReferenceBackgroundRenderer.</summary>
    private void DrawReferenceBackground(RawRectF bounds, InstrumentSkinReference reference,
        ReferenceBackgroundLayer layer, float layoutScale, float backgroundOpacity)
    {
        if (layer.Alpha <= 0 || !reference.Assets.TryGetValue(layer.URL, out var asset))
            return;

        float sx = (bounds.Right - bounds.Left) / DesignWidth;
        float sy = (bounds.Bottom - bounds.Top) / DesignHeight;
        float alpha = (float)Math.Clamp(layer.Alpha * backgroundOpacity, 0, 1);
        var fit = layer.Fit;
        float scale = (float)fit.Scale * layoutScale;
        float w = asset.SourceWidth * scale;
        float h = asset.SourceHeight * scale;
        float bottomOffset = (float)fit.BottomOffsetPx * layoutScale;
        float bottom = DesignHeight + bottomOffset;

        var oldBlend = _context.PrimitiveBlend;
        try
        {
            if (layer.Blend == "add")
                _context.PrimitiveBlend = PrimitiveBlend.Add;

            ID2D1Bitmap1 ResolveBitmap(InstrumentSkinAsset src) =>
                layer.Tint != 0xffffff ? GetTintedBitmap(src, layer.Tint) : GetBitmap(src);

            void DrawDesign(InstrumentSkinAsset src, float x, float y, float dw, float dh, bool mirror = false)
            {
                var dest = new RawRectF(bounds.Left + x * sx, bounds.Top + y * sy,
                    bounds.Left + (x + dw) * sx, bounds.Top + (y + dh) * sy);
                if (dest.Right <= dest.Left || dest.Bottom <= dest.Top)
                    return;
                var bmp = ResolveBitmap(src);
                if (!mirror)
                {
                    _context.DrawBitmap(bmp, dest, alpha, InterpolationMode.Linear, null, null);
                    return;
                }
                var prev = _context.Transform;
                _context.Transform = Matrix3x2.CreateScale(-1, 1, new((dest.Left + dest.Right) / 2f, 0)) * prev;
                try { _context.DrawBitmap(bmp, dest, alpha, InterpolationMode.Linear, null, null); }
                finally { _context.Transform = prev; }
            }

            switch (fit.Kind)
            {
                case "stretch":
                    DrawDesign(asset, 0, 0, DesignWidth, DesignHeight);
                    break;
                case "bottomBand":
                    float topY = DesignHeight * (float)fit.TopRatio;
                    DrawDesign(asset, 0, topY, DesignWidth, DesignHeight - topY);
                    break;
                case "center":
                    float cy = fit.YAnchor == "center"
                        ? (DesignHeight - h) / 2f + bottomOffset
                        : bottom - h;
                    DrawDesign(asset, (DesignWidth - w) / 2f, cy, w, h);
                    break;
                case "tile":
                    if (w <= 0 || h <= 0) break;
                    float phase = ((DesignWidth - w) / 2f) % w;
                    for (float x = phase - w; x < DesignWidth; x += w)
                        DrawDesign(asset, x, bottom - h, w, h);
                    break;
                case "mirroredArch":
                    if (fit.WingURL is null || !reference.Assets.TryGetValue(fit.WingURL, out var wing))
                        break;
                    float wingW = wing.SourceWidth * scale;
                    float wingH = wing.SourceHeight * scale;
                    if (wingW <= 0 || wingH <= 0)
                        break;
                    DrawDesign(asset, DesignWidth / 2f - w, bottom - h, w, h, mirror: false);
                    DrawDesign(asset, DesignWidth / 2f, bottom - h, w, h, mirror: true);
                    for (float x = DesignWidth / 2f - w; x > 0; x -= wingW)
                        DrawDesign(wing, x - wingW, bottom - wingH, wingW, wingH, mirror: false);
                    for (float x = DesignWidth / 2f + w; x < DesignWidth; x += wingW)
                        DrawDesign(wing, x, bottom - wingH, wingW, wingH, mirror: true);
                    break;
                case "symmetricPair":
                    float edge = (float)fit.EdgeOffsetPx * layoutScale;
                    float? centerOff = fit.CenterOffsetPx.HasValue ? (float)fit.CenterOffsetPx.Value * layoutScale : null;
                    float top = (float)fit.TopOffsetPx * layoutScale;
                    float y = fit.YAnchor == "top" ? top : bottom - h;
                    float leftX = centerOff.HasValue ? DesignWidth / 2f - centerOff.Value - w : edge;
                    DrawDesign(asset, leftX, y, w, h, mirror: false);
                    bool mirrorRight = string.IsNullOrEmpty(fit.RightURL);
                    var rightAsset = !mirrorRight && reference.Assets.TryGetValue(fit.RightURL!, out var explicitRight)
                        ? explicitRight : asset;
                    float rw = rightAsset.SourceWidth * scale;
                    float rh = rightAsset.SourceHeight * scale;
                    float rightX = centerOff.HasValue ? DesignWidth / 2f + centerOff.Value : DesignWidth - edge - rw;
                    float rightY = mirrorRight ? y : (fit.YAnchor == "top" ? top : bottom - rh);
                    DrawDesign(rightAsset, rightX, rightY, rw, rh, mirror: mirrorRight);
                    break;
                default:
                    DrawDesign(asset, 0, 0, DesignWidth, DesignHeight);
                    break;
            }
        }
        finally
        {
            _context.PrimitiveBlend = oldBlend;
        }
    }

    private void DrawMirrored(InstrumentSkinAsset asset, RawRectF bounds, float alpha)
    {
        var transform = _context.Transform;
        _context.Transform = Matrix3x2.CreateScale(-1, 1, new((bounds.Left + bounds.Right) / 2, 0)) * transform;
        try { DrawBitmap(asset, bounds, alpha); }
        finally { _context.Transform = transform; }
    }

    private void DrawHoldBeam(InstrumentSkin skin, float designScale, float judgeY, float x, float headY, float tailY, bool active)
    {
        float beamHeadY = Math.Min(judgeY, headY) + 6f * designScale;
        float beamTailY = tailY - 20f * designScale;
        if (beamHeadY <= beamTailY)
            return;

        float totalW = Math.Max(18f, 144f * designScale);
        var rect = new RawRectF(x - totalW / 2f, beamTailY, x + totalW / 2f, beamHeadY);
        float opacity = active ? 1f : 0.82f;

        if (skin.GetTexture(InstrumentSkinTexture.HoldBeam) is { } customBeam)
        {
            DrawBitmap(customBeam, rect, opacity);
            return;
        }

        uint holdColor = skin.Reference?.Definition.HoldColor ??
            (((uint)skin.Palette.Hold.R << 16) | ((uint)skin.Palette.Hold.G << 8) | skin.Palette.Hold.B);
        var beamBmp = GetOrCreateHoldBeamBitmap(holdColor);
        _context.DrawBitmap(beamBmp, rect, opacity, InterpolationMode.Linear, null, null);
    }

    private unsafe ID2D1Bitmap1 GetOrCreateHoldBeamBitmap(uint color)
    {
        if (_holdBeamBitmaps.TryGetValue(color, out var existing))
            return existing;

        const int w = 144, h = 512;
        byte r = (byte)(color >> 16), g = (byte)(color >> 8), b = (byte)color;
        byte rb = (byte)Math.Min(255, r + 55), gb = (byte)Math.Min(255, g + 55), bb = (byte)Math.Min(255, b + 55);
        byte[] pixels = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            float t = y / (float)(h - 1);
            // Body vertical gradient matching MusicHoldBeamTexture.cs
            float bodyAlpha = t < 0.12f ? t / 0.12f * 0.12f
                : t < 0.40f ? 0.12f + (t - 0.12f) / 0.28f * 0.12f
                : t < 0.75f ? 0.24f + (t - 0.40f) / 0.35f * 0.10f
                : t < 0.95f ? 0.34f + (t - 0.75f) / 0.20f * 0.06f
                : 0.40f + (t - 0.95f) / 0.05f * 0.04f;
            float brightMix = Math.Clamp((t - 0.75f) / 0.20f, 0f, 1f);
            float br = r + (rb - r) * brightMix, bg = g + (gb - g) * brightMix, bbl = b + (bb - b) * brightMix;

            float glowAlpha = t < 0.3f ? t / 0.3f * 0.18f
                : t < 0.8f ? 0.18f + (t - 0.3f) / 0.5f * 0.32f
                : 0.50f + (t - 0.8f) / 0.2f * 0.20f;
            float edgeAlpha = t < 0.2f ? 0.02f + t / 0.2f * 0.43f
                : t < 0.65f ? 0.45f + (t - 0.2f) / 0.45f * 0.40f
                : 0.85f + (t - 0.65f) / 0.35f * 0.13f;

            int rowOffset = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                float pr = 0, pg = 0, pb = 0, pa = 0;
                if (x >= 10 && x <= 134)
                {
                    pr = br * bodyAlpha; pg = bg * bodyAlpha; pb = bbl * bodyAlpha; pa = bodyAlpha;
                }

                float dEdge = MathF.Min(MathF.Abs(x - 10f), MathF.Abs(x - 134f));
                if (dEdge <= 4.5f)
                {
                    float ga = glowAlpha * (1f - dEdge / 4.5f) * 0.75f;
                    float inv = 1f - ga;
                    pr = rb * ga + pr * inv; pg = gb * ga + pg * inv; pb = bb * ga + pb * inv; pa = ga + pa * inv;
                }
                if (dEdge <= 1.4f)
                {
                    float ea = edgeAlpha * Math.Clamp(1.4f - dEdge, 0f, 1f);
                    float inv = 1f - ea;
                    pr = 255f * ea + pr * inv; pg = 255f * ea + pg * inv; pb = 255f * ea + pb * inv; pa = ea + pa * inv;
                }

                int idx = rowOffset + x * 4;
                pixels[idx] = (byte)Math.Clamp(MathF.Round(pb), 0, 255);
                pixels[idx + 1] = (byte)Math.Clamp(MathF.Round(pg), 0, 255);
                pixels[idx + 2] = (byte)Math.Clamp(MathF.Round(pr), 0, 255);
                pixels[idx + 3] = (byte)Math.Clamp(MathF.Round(pa * 255f), 0, 255);
            }
        }

        fixed (byte* pointer = pixels)
        {
            var bmp = _context.CreateBitmap(new SizeI(w, h), (nint)pointer, (uint)w * 4,
                new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96));
            _holdBeamBitmaps[color] = bmp;
            return bmp;
        }
    }

    private void DrawHit(InstrumentSkin skin, InstrumentPlayfieldGeometry geometry, float designScale,
        InstrumentHitEvent hit, double age, float intensity)
    {
        var center = geometry.GetStrikePoint(hit.Lane);
        if (skin.Reference is { } reference)
        {
            var animation = reference.Definition.Hit;
            int frame = animation.FrameAt(age);
            if (frame < 0)
                return;
            if (reference.Assets.TryGetValue(animation.URL, out var atlas) &&
                TryGetAtlasBounds(atlas, animation.FrameSize, animation.Columns, frame, out var source))
            {
                float radius = (float)animation.DisplaySize * designScale / 2f;
                DrawBitmap(atlas, Around(center, radius), intensity, source: source);
                if (animation.AdditiveURL is { } additive && reference.Assets.TryGetValue(additive, out var light) &&
                    TryGetAtlasBounds(light, animation.FrameSize, animation.Columns, frame, out var additiveSource))
                {
                    var old = _context.PrimitiveBlend;
                    _context.PrimitiveBlend = PrimitiveBlend.Add;
                    try { DrawBitmap(light, Around(center, radius), intensity, source: additiveSource); }
                    finally { _context.PrimitiveBlend = old; }
                }
                return;
            }
        }

        float progress = (float)Math.Clamp(age / Math.Max(150.0, skin.HitEffectDurationMs), 0, 1);
        float inv = 1f - progress;
        float easeOut = 1f - inv * inv * inv;
        float ringRadius = (25f + 55f * easeOut) * designScale;
        float ringAlpha = (1f - easeOut) * 0.85f * intensity;
        if (skin.GetTexture(InstrumentSkinTexture.HitShockwave) is { } shockwave)
            DrawBitmap(shockwave, Around(center, ringRadius), ringAlpha);
        else
            _context.DrawEllipse(new(center, ringRadius, ringRadius), Brush(skin.Palette.Primary, ringAlpha), Math.Max(1f, 2.5f * designScale));
        float flowerRadius = 55f * designScale * (0.5f + 0.6f * easeOut);
        DrawBitmap(skin.GetTexture(InstrumentSkinTexture.HitFlower) ?? skin.GetTexture(InstrumentSkinTexture.NoteTap),
            Around(center, flowerRadius), (1f - progress) * 0.95f * intensity);
    }
}
