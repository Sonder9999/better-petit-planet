using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.AutoInstrument.Skins;
using DrawingColor = System.Drawing.Color;

namespace BetterPetitPlanet.App.Controls;

/// <summary>
/// Reference-faithful in-app WPF playfield preview control.
/// Mirrors better_petit_planet's exact geometry, cached background stitching,
/// 144x512 translucent hold beams, 10-layer Nahida hold particles, flared sync ribbons,
/// 64-frame hit bursts, and translucent keycap pills.
/// </summary>
public sealed class InstrumentPlayfieldPreviewControl : FrameworkElement
{
    private static readonly double[] LaneAnchors =
    [
        598.0 / 2560.0, 826.0 / 2560.0, 1052.0 / 2560.0, 1280.0 / 2560.0,
        1508.0 / 2560.0, 1734.0 / 2560.0, 1960.0 / 2560.0
    ];

    private static readonly Brush ActiveKeycapBrush = FrozenBrush(Color.FromArgb(245, 255, 255, 255));
    private static readonly Brush InactiveKeycapBrush = FrozenBrush(Color.FromArgb(209, 255, 255, 255));
    private static readonly Brush AutoGlowHaloBrush = FrozenBrush(Color.FromArgb(99, 126, 227, 196));
    private static readonly Brush AutoGlowStrokeBrush = FrozenBrush(Color.FromArgb(180, 126, 227, 196));
    private static readonly Brush KeyTextBrush = FrozenBrush(Color.FromRgb(43, 61, 85));
    private static readonly Pen LaneGuidePen = FrozenPen(Color.FromArgb(50, 255, 255, 255), 1.2);
    private static readonly Pen CenterGuidePen = FrozenPen(Color.FromArgb(100, 126, 227, 196), 1.8);
    private static readonly Brush JudgeBarBrush = FrozenBrush(Color.FromArgb(230, 255, 255, 255));
    private static readonly Brush JudgeRingBrush = FrozenBrush(Color.FromArgb(115, 255, 255, 255));

    public static readonly DependencyProperty SkinProperty = DependencyProperty.Register(
        nameof(Skin), typeof(InstrumentSkin), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(InstrumentSkin.Default, FrameworkPropertyMetadataOptions.AffectsRender, OnSkinChanged));

    public static readonly DependencyProperty RenderStyleProperty = DependencyProperty.Register(
        nameof(RenderStyle), typeof(InstrumentRenderStyle), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(InstrumentRenderStyle.Default, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying), typeof(bool), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(true, OnPlaybackStateChanged));

    private readonly InstrumentPreviewSource _preview = new();
    private readonly Dictionary<InstrumentSkinAsset, BitmapSource> _bitmapCache = [];
    private readonly Dictionary<(InstrumentSkinAsset, uint, bool), BitmapSource> _tintedCache = [];
    private readonly Dictionary<uint, BitmapSource> _holdBeamCache = [];
    private readonly List<PerformanceEvent> _visible = [];
    private BitmapSource[]? _cachedHitFrames;
    private InstrumentSkin? _cachedHitSkin;
    private BitmapSource? _cachedBackground;
    private (InstrumentSkin? Skin, int W, int H, double Scale) _cachedBackgroundKey;
    private bool _renderingHooked;
    private TimeSpan? _lastRender;
    internal InstrumentPreviewSource Source => _preview;

    public InstrumentPlayfieldPreviewControl()
    {
        ClipToBounds = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public InstrumentSkin Skin
    {
        get => (InstrumentSkin)GetValue(SkinProperty);
        set => SetValue(SkinProperty, value);
    }

    public InstrumentRenderStyle RenderStyle
    {
        get => (InstrumentRenderStyle)GetValue(RenderStyleProperty);
        set => SetValue(RenderStyleProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public void ResetDemo()
    {
        _preview.Reset();
        InvalidateVisual();
    }

    private static void OnSkinChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not InstrumentPlayfieldPreviewControl control)
            return;
        control._holdBeamCache.Clear();
        control._bitmapCache.Clear();
        control._tintedCache.Clear();
        control._cachedHitFrames = null;
        control._cachedHitSkin = null;
        control._cachedBackground = null;
        control._cachedBackgroundKey = default;
    }

    private static void OnPlaybackStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not InstrumentPlayfieldPreviewControl control)
            return;
        if ((bool)e.NewValue)
            control._preview.Start();
        else
            control._preview.Pause();
        control.UpdateRenderingHook();
        control.InvalidateVisual();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (IsPlaying)
            _preview.Start();
        else
            _preview.Pause();
        UpdateRenderingHook();
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachRenderingHook();

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateRenderingHook();
        if (IsVisible)
            InvalidateVisual();
    }

    private void UpdateRenderingHook()
    {
        bool shouldHook = IsLoaded && IsVisible && IsPlaying;
        if (shouldHook && !_renderingHooked)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _renderingHooked = true;
        }
        else if (!shouldHook && _renderingHooked)
        {
            DetachRenderingHook();
        }
    }

    private void DetachRenderingHook()
    {
        if (!_renderingHooked)
            return;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _renderingHooked = false;
        _lastRender = null;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame) return;
        if (_lastRender is { } last && frame.RenderingTime == last) return;
        _lastRender = frame.RenderingTime;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 4 || height < 4)
            return;

        var skin = Skin ?? InstrumentSkin.Default;
        var style = RenderStyle ?? InstrumentRenderStyle.Default;
        var effects = style.Effects;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Clean dark backdrop behind transparent background opacity levels.
        dc.DrawRectangle(FrozenBrush(Color.FromRgb(22, 26, 34)), null, new Rect(0, 0, width, height));

        double layoutScale = Math.Clamp(style.Layout.Scale, 0.7, 1.5);
        double scale = (width / 1920.0) * layoutScale;
        double spawnY = 0;
        double judgeY = height * 0.78;
        double fallDistance = judgeY - spawnY;

        double LaneX(int lane) => LaneAnchors[Math.Clamp(lane, 0, 6)] * width;
        double TimeToY(double noteTimeMs, double displayMs, double fallMs) =>
            judgeY - ((noteTimeMs - displayMs) / Math.Max(1.0, fallMs)) * fallDistance;

        // 1. Background (exact 1920x1080 composited reference background, cached per size/skin/scale).
        if (effects.ShowBackgroundDeco && effects.BackgroundOpacity > 0.001)
            DrawBackground(dc, width, height, layoutScale, effects.BackgroundOpacity, skin, dpi);

        // 2. Vertical lane guides.
        if (effects.LaneGuides)
        {
            for (int i = 0; i < 7; i++)
            {
                double x = LaneX(i);
                dc.DrawLine(i == 3 ? CenterGuidePen : LaneGuidePen, new Point(x, spawnY), new Point(x, judgeY));
            }
        }

        // 3. Continuous luminous judgement bar.
        double barMinX = LaneX(0) - 90.0 * scale;
        double barMaxX = LaneX(6) + 90.0 * scale;
        var barPen = new Pen(JudgeBarBrush, Math.Max(1.4, 3.0 * scale));
        barPen.Freeze();
        dc.DrawLine(barPen, new Point(barMinX, judgeY), new Point(barMaxX, judgeY));

        // Capture isolated synthetic preview state.
        var (snapshot, hits) = _preview.Capture(style, skin.HitEffectDurationMs);
        double displayMs = snapshot.Session.PositionMs + style.VisualOffsetMs;
        double fallMs = Math.Max(500.0, style.NoteTravelTimeMs);
        double intensity = Math.Clamp(effects.Intensity, 0.1, 1.0);

        _visible.Clear();
        _visible.AddRange(snapshot.Chart.GetVisibleNotes(displayMs, displayMs + fallMs));

        // 4. Translucent hold beams (144px design width, tail +20px, head +6px).
        var holdBeamBmp = GetHoldBeamBitmap(skin);
        double beamWidth = Math.Max(18.0 * layoutScale, 144.0 * scale);
        double tailExt = Math.Max(3.0 * layoutScale, 20.0 * scale);
        foreach (var note in _visible)
        {
            if (note.Kind != PerformanceNoteKind.Hold || note.EndMs <= displayMs)
                continue;
            double x = LaneX((int)note.Lane);
            double headY = Math.Min(judgeY, TimeToY(note.TimeMs, displayMs, fallMs)) + 6.0 * scale;
            double tailY = TimeToY(note.EndMs, displayMs, fallMs) - tailExt;
            double beamH = Math.Max(0, headY - tailY);
            if (beamH <= 0)
                continue;
            bool isHeld = note.TimeMs <= displayMs && (snapshot.Session.ActiveLanes & (1UL << (int)note.Lane)) != 0;
            dc.PushOpacity(isHeld ? 1.0 : 0.82);
            dc.DrawImage(holdBeamBmp, new Rect(x - beamWidth / 2.0, tailY, beamWidth, beamH));
            dc.Pop();
        }

        // 5. Flared chord sync ribbons.
        if (effects.SyncLines)
            DrawSyncRibbons(dc, displayMs, fallMs, scale, intensity, judgeY, LaneX, TimeToY);

        // 6. Crisp white judgement points with subtle ring.
        var ringPen = new Pen(JudgeRingBrush, Math.Max(1.0, 1.5 * scale));
        ringPen.Freeze();
        for (int i = 0; i < 7; i++)
        {
            var pt = new Point(LaneX(i), judgeY);
            dc.DrawEllipse(null, ringPen, pt, 18.0 * scale, 18.0 * scale);
            dc.DrawEllipse(Brushes.White, null, pt, 13.0 * scale, 13.0 * scale);
        }

        // 7. Ten-layer Nahida / Reference hold particles BELOW pinned hold head sprites.
        if (effects.HoldGlow && intensity > 0.001)
            DrawHoldParticles(dc, skin, displayMs, scale, judgeY, intensity, snapshot.Session.ActiveLanes, LaneX);

        // 8. Note sprites (hold head stays pinned at judgeY while holding; full-size tail flower).
        DrawNoteSprites(dc, skin, displayMs, fallMs, scale, layoutScale, judgeY, LaneX, TimeToY);

        // 9. Tap hit bursts (64-frame Nahida hit atlas or smooth cubic ease-out fallback).
        if (effects.HitBursts && intensity > 0.001)
            DrawHitBursts(dc, skin, hits, scale, judgeY, intensity, LaneX);

        // 10. Subtle active lane halo + crisp translucent white keycaps.
        DrawKeyFeedbackAndLabels(dc, style, snapshot.Session.ActiveLanes, scale, judgeY, intensity, dpi, LaneX);
    }

    private void DrawBackground(DrawingContext dc, double width, double height, double layoutScale,
        double opacity, InstrumentSkin skin, double dpi)
    {
        if (skin.Reference is { } reference)
        {
            var key = (skin, (int)Math.Ceiling(width), (int)Math.Ceiling(height), Math.Round(layoutScale, 3));
            if (_cachedBackground is null || _cachedBackgroundKey != key)
            {
                _cachedBackground = InstrumentPlayfieldVisuals.RenderReferenceBackground(
                    width, height, layoutScale, reference, GetBitmap, dpi);
                _cachedBackgroundKey = key;
            }
            dc.PushOpacity(Math.Clamp(opacity, 0, 1));
            dc.DrawImage(_cachedBackground, new Rect(0, 0, width, height));
            dc.Pop();
            return;
        }

        dc.PushOpacity(Math.Clamp(opacity, 0, 1));
        dc.DrawRectangle(CreateBrush(skin.Palette.Background, 1.0), null, new Rect(0, 0, width, height));
        if (skin.GetTexture(InstrumentSkinTexture.Background) is { } bg)
            dc.DrawImage(GetBitmap(bg), new Rect(0, 0, width, height));
        if (skin.GetTexture(InstrumentSkinTexture.BackgroundGradient) is { } grad)
            dc.DrawImage(GetBitmap(grad), new Rect(0, 0, width, height));
        dc.Pop();
    }

    private void DrawSyncRibbons(DrawingContext dc, double displayMs, double fallMs, double scale, double intensity,
        double judgeY, Func<int, double> laneX, Func<double, double, double, double> timeToY)
    {
        for (int i = 0; i < _visible.Count;)
        {
            var head = _visible[i++];
            if (head.TimeMs <= displayMs || head.SyncGroupId is null)
                continue;

            int minLane = (int)head.Lane;
            int maxLane = minLane;
            while (i < _visible.Count && _visible[i].TimeMs == head.TimeMs)
            {
                int l = (int)_visible[i++].Lane;
                minLane = Math.Min(minLane, l);
                maxLane = Math.Max(maxLane, l);
            }
            if (maxLane > minLane)
            {
                double y = Math.Min(judgeY, timeToY(head.TimeMs, displayMs, fallMs));
                InstrumentPlayfieldVisuals.DrawSyncRibbon(dc, laneX(minLane), laneX(maxLane), y, scale, intensity);
            }
        }
    }

    private void DrawHoldParticles(DrawingContext dc, InstrumentSkin skin, double displayMs, double scale,
        double judgeY, double intensity, ulong activeLanes, Func<int, double> laneX)
    {
        if (skin.Reference is not { } reference)
            return;

        IReadOnlyList<HoldParticleStyle> styles = reference.Definition.Id.Equals("nahida", StringComparison.OrdinalIgnoreCase)
            ? NahidaHoldParticles.Styles
            : reference.Definition.HoldStyles.Select(s => new HoldParticleStyle(
                s.Texture, s.Size, s.LifeMs, s.IntervalMs, s.Opacity, s.Color, s.Motion, s.Blend == "add")).ToArray();

        double effectScale = scale * skin.HitEffectScale;
        foreach (var note in _visible)
        {
            if (note.Kind != PerformanceNoteKind.Hold || note.TimeMs > displayMs || note.EndMs <= displayMs)
                continue;
            int lane = (int)note.Lane;
            if ((activeLanes & (1UL << lane)) == 0)
                continue;

            double ageMs = displayMs - note.TimeMs;
            double x = laneX(lane);

            for (int layer = 0; layer < styles.Count; layer++)
            {
                var pStyle = styles[layer];
                string assetPath = NahidaHoldParticles.AssetRelativePath(pStyle.Texture);
                if (!reference.Assets.TryGetValue(assetPath, out var asset))
                    continue;
                var bmp = GetTintedBitmap(asset, pStyle.Color, pStyle.Additive);

                for (int slot = 0; slot < pStyle.Slots; slot++)
                {
                    var p = NahidaHoldParticles.Evaluate(pStyle, lane, layer, slot, ageMs);
                    if (p is null)
                        continue;

                    double alpha = Math.Clamp(p.Value.Alpha * intensity, 0, 1);
                    double size = p.Value.Size * effectScale;
                    if (alpha <= 0.001 || size <= 0.5)
                        continue;

                    double px = x + p.Value.X * effectScale;
                    double py = judgeY + p.Value.Y * effectScale;
                    var rect = new Rect(px - size / 2.0, py - size / 2.0, size, size);

                    dc.PushOpacity(alpha);
                    if (Math.Abs(p.Value.Rotation) > 1e-4)
                    {
                        dc.PushTransform(new RotateTransform(p.Value.Rotation * (180.0 / Math.PI), px, py));
                        dc.DrawImage(bmp, rect);
                        dc.Pop();
                    }
                    else
                    {
                        dc.DrawImage(bmp, rect);
                    }
                    dc.Pop();
                }
            }
        }
    }

    private void DrawNoteSprites(DrawingContext dc, InstrumentSkin skin, double displayMs, double fallMs,
        double scale, double layoutScale, double judgeY, Func<int, double> laneX, Func<double, double, double, double> timeToY)
    {
        var tapTex = skin.GetTexture(InstrumentSkinTexture.NoteTap);
        var holdTex = skin.GetTexture(InstrumentSkinTexture.NoteHold) ?? tapTex;
        double fallbackW = Math.Max(24.0 * layoutScale, 120.0 * scale);
        Size holdSize = holdTex is not null ? new Size(holdTex.SourceWidth * scale, holdTex.SourceHeight * scale) : new Size(fallbackW, fallbackW);
        Size tapSize = tapTex is not null ? new Size(tapTex.SourceWidth * scale, tapTex.SourceHeight * scale) : new Size(fallbackW, fallbackW);

        foreach (var note in _visible)
        {
            double x = laneX((int)note.Lane);
            if (note.Kind == PerformanceNoteKind.Hold)
            {
                if (note.EndMs <= displayMs)
                    continue;
                double headY = Math.Min(judgeY, timeToY(note.TimeMs, displayMs, fallMs));
                DrawSingleNote(dc, holdTex, holdSize, x, headY, skin.Palette.Hold, skin.Palette.Secondary);
                if (note.EndMs <= displayMs + fallMs)
                {
                    double tailY = timeToY(note.EndMs, displayMs, fallMs);
                    DrawSingleNote(dc, holdTex, holdSize, x, tailY, skin.Palette.Hold, skin.Palette.Secondary);
                }
            }
            else if (note.TimeMs > displayMs)
            {
                double y = Math.Min(judgeY, timeToY(note.TimeMs, displayMs, fallMs));
                DrawSingleNote(dc, tapTex, tapSize, x, y, skin.Palette.Primary, skin.Palette.Secondary);
            }
        }
    }

    private void DrawSingleNote(DrawingContext dc, InstrumentSkinAsset? tex, Size size, double x, double y,
        DrawingColor fill, DrawingColor stroke)
    {
        if (tex is not null)
        {
            dc.DrawImage(GetBitmap(tex), new Rect(x - size.Width / 2.0, y - size.Height / 2.0, size.Width, size.Height));
            return;
        }
        var pen = new Pen(CreateBrush(stroke, 1.0), Math.Max(1.2, size.Width * 0.04));
        pen.Freeze();
        dc.DrawEllipse(CreateBrush(fill, 1.0), pen, new Point(x, y), size.Width / 2.0, size.Height / 2.0);
    }

    private void DrawHitBursts(DrawingContext dc, InstrumentSkin skin, IReadOnlyList<InstrumentHitEvent> hits,
        double scale, double judgeY, double intensity, Func<int, double> laneX)
    {
        if (hits.Count == 0)
            return;

        if (!ReferenceEquals(_cachedHitSkin, skin))
        {
            _cachedHitSkin = skin;
            _cachedHitFrames = null;
            if (skin.Reference is { } reference && reference.Assets.TryGetValue(reference.Definition.Hit.URL, out var atlas))
            {
                var anim = reference.Definition.Hit;
                _cachedHitFrames = InstrumentPlayfieldVisuals.SliceAtlas(GetBitmap(atlas), anim.FrameSize, anim.Columns, anim.FrameCount);
            }
        }

        long now = TimeProvider.System.GetTimestamp();
        foreach (var hit in hits)
        {
            double ageMs = TimeProvider.System.GetElapsedTime(hit.Timestamp, now).TotalMilliseconds;
            if (ageMs < 0)
                continue;
            double x = laneX((int)hit.Lane);

            if (_cachedHitFrames is { Length: > 0 } frames && skin.Reference is { } reference)
            {
                int idx = reference.Definition.Hit.FrameAt(ageMs);
                if (idx < 0 || idx >= frames.Length)
                    continue;
                double size = reference.Definition.Hit.DisplaySize * scale * skin.HitEffectScale;
                dc.PushOpacity(intensity);
                dc.DrawImage(frames[idx], new Rect(x - size / 2.0, judgeY - size / 2.0, size, size));
                dc.Pop();
            }
            else
            {
                double duration = Math.Max(200.0, skin.HitEffectDurationMs);
                if (ageMs > duration)
                    continue;
                double progress = ageMs / duration;
                double inv = 1.0 - progress;
                double easeOut = 1.0 - inv * inv * inv;
                double ringR = (25.0 + 55.0 * easeOut) * scale * skin.HitEffectScale;
                var pen = new Pen(CreateBrush(skin.Palette.Primary, (1.0 - easeOut) * 0.85 * intensity), Math.Max(1.5, 2.5 * scale));
                pen.Freeze();
                dc.DrawEllipse(null, pen, new Point(x, judgeY), ringR, ringR);
            }
        }
    }

    private void DrawKeyFeedbackAndLabels(DrawingContext dc, InstrumentRenderStyle style, ulong activeLanes,
        double scale, double judgeY, double intensity, double dpi, Func<int, double> laneX)
    {
        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        double fontSize = Math.Max(11.0, 30.0 * scale);
        double corner = 8.0 * scale;

        for (int i = 0; i < 7; i++)
        {
            double x = laneX(i);
            bool active = (activeLanes & (1UL << i)) != 0;

            if (active)
            {
                dc.PushOpacity(0.45 * intensity);
                dc.DrawEllipse(AutoGlowHaloBrush, null, new Point(x, judgeY), 48.0 * scale, 48.0 * scale);
                dc.Pop();
            }

            if (!style.Effects.ShowKeyLabels)
                continue;

            string keyText = i < style.KeyLabels.Count ? style.KeyLabels[i] : InstrumentRenderStyle.DefaultKeyLabels[i];
            var formatted = new FormattedText(keyText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, fontSize, KeyTextBrush, dpi);
            double centerY = judgeY + 56.0 * scale;
            double pad = 14.0 * scale;
            var pill = new Rect(x - formatted.Width / 2.0 - pad, centerY - formatted.Height / 2.0 - pad * 0.3,
                formatted.Width + pad * 2.0, formatted.Height + pad * 0.6);

            if (active)
            {
                var halo = pill;
                halo.Inflate(3.0 * scale, 3.0 * scale);
                dc.DrawRoundedRectangle(AutoGlowHaloBrush, null, halo, corner + 2.0 * scale, corner + 2.0 * scale);
                var strokePen = new Pen(AutoGlowStrokeBrush, Math.Max(1.0, 1.5 * scale));
                strokePen.Freeze();
                dc.DrawRoundedRectangle(ActiveKeycapBrush, strokePen, pill, corner, corner);
            }
            else
            {
                dc.DrawRoundedRectangle(InactiveKeycapBrush, null, pill, corner, corner);
            }

            dc.DrawText(formatted, new Point(x - formatted.Width / 2.0, centerY - formatted.Height / 2.0));
        }
    }

    private BitmapSource GetHoldBeamBitmap(InstrumentSkin skin)
    {
        if (skin.GetTexture(InstrumentSkinTexture.HoldBeam) is { } custom)
            return GetBitmap(custom);
        uint holdColor = skin.Reference?.Definition.HoldColor ??
            (((uint)skin.Palette.Hold.R << 16) | ((uint)skin.Palette.Hold.G << 8) | skin.Palette.Hold.B);
        if (!_holdBeamCache.TryGetValue(holdColor, out var cached))
        {
            cached = InstrumentPlayfieldVisuals.CreateHoldBeamTexture(holdColor);
            _holdBeamCache[holdColor] = cached;
        }
        return cached;
    }

    private BitmapSource GetBitmap(InstrumentSkinAsset asset)
    {
        if (_bitmapCache.TryGetValue(asset, out var cached))
            return cached;
        var bmp = InstrumentPlayfieldVisuals.ToBitmapSource(asset);
        _bitmapCache[asset] = bmp;
        return bmp;
    }

    private BitmapSource GetTintedBitmap(InstrumentSkinAsset asset, uint rgb, bool additive)
    {
        var key = (asset, rgb, additive);
        if (_tintedCache.TryGetValue(key, out var cached))
            return cached;
        var bmp = InstrumentPlayfieldVisuals.CreateTintedBitmap(asset, rgb, additive);
        _tintedCache[key] = bmp;
        return bmp;
    }

    private static SolidColorBrush CreateBrush(DrawingColor c, double opacity)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(Math.Round(c.A * opacity), 0, 255), c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    private static Brush FrozenBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen FrozenPen(Color c, double thickness) { var p = new Pen(FrozenBrush(c), thickness); p.Freeze(); return p; }
}
