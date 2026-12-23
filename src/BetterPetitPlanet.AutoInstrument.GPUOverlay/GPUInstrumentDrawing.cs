using System.Numerics;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.AutoInstrument.Skins;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using Color = System.Drawing.Color;
using PixelFormat = Vortice.DCommon.PixelFormat;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

internal sealed partial class GPUInstrumentDrawing : IDisposable
{
    private readonly ID2D1DeviceContext _context;
    private readonly ID2D1SolidColorBrush _brush;
    private readonly IDWriteFactory _textFactory;
    private readonly IDWriteTextLayout?[] _labels = new IDWriteTextLayout?[7];
    private readonly string[] _labelTexts = new string[7];
    private readonly Dictionary<InstrumentSkinAsset, ID2D1Bitmap1> _bitmaps = [];
    private readonly Dictionary<(InstrumentSkinAsset Asset, uint Color), ID2D1Bitmap1> _tintedBitmaps = [];
    private readonly Dictionary<uint, ID2D1Bitmap1> _holdBeamBitmaps = [];
    private readonly List<PerformanceEvent> _visible = [];
    private InstrumentSkin? _skin;
    private float _labelScale;
    private long _revision;
    private Guid _sessionId;

    public GPUInstrumentDrawing(ID2D1DeviceContext context)
    {
        _context = context;
        _brush = context.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
        try { _textFactory = DWrite.DWriteCreateFactory<IDWriteFactory>(); }
        catch { _brush.Dispose(); throw; }
    }

    public void Draw(in GPUOverlayFrame frame, InstrumentRenderSnapshot snapshot, InstrumentSkin skin,
        IReadOnlyList<InstrumentHitEvent> hits, TimeProvider clock)
    {
        if (!ReferenceEquals(_skin, skin))
        {
            DisposeBitmaps();
            _skin = skin;
            Array.Clear(_heldEffects);
        }
        if (_revision != snapshot.Session.Revision || _sessionId != snapshot.Session.SessionId)
        {
            _revision = snapshot.Session.Revision;
            _sessionId = snapshot.Session.SessionId;
            Array.Clear(_heldEffects);
        }

        var style = snapshot.Style;
        var effects = style.Effects;
        var geometry = new InstrumentPlayfieldGeometry(frame.WidthDIP, frame.HeightDIP, style.Layout);
        if (geometry.Scale <= 0)
            return;

        float designScale = frame.WidthDIP / 1920f * (float)style.Layout.Scale;
        var bgBounds = new RawRectF(0, 0, frame.WidthDIP, frame.HeightDIP);
        if (effects.ShowBackgroundDeco && effects.BackgroundOpacity > 0.001)
            DrawBackground(bgBounds, geometry, skin, (float)style.Layout.Scale, (float)effects.BackgroundOpacity);

        var palette = skin.Palette;
        if (effects.LaneGuides)
        {
            for (int i = 0; i < _labels.Length; i++)
            {
                float x = geometry.GetLaneX((InstrumentLane)i);
                var guideColor = i == 3 ? Color.FromArgb(100, 126, 227, 196) : Color.FromArgb(50, 255, 255, 255);
                _context.DrawLine(new(x, geometry.SpawnY), new(x, geometry.StrikeY),
                    Brush(guideColor), i == 3 ? 1.8f : 1.2f);
            }
        }

        float judgeLeft = geometry.GetLaneX(InstrumentLane.A) - 90f * designScale;
        float judgeRight = geometry.GetLaneX(InstrumentLane.L) + 90f * designScale;
        _context.DrawLine(new(judgeLeft, geometry.StrikeY), new(judgeRight, geometry.StrikeY),
            Brush(Color.FromArgb(230, 255, 255, 255)), Math.Max(1.5f, 3f * designScale));

        double position = snapshot.GetDisplayTimeMs(frame.MonotonicTimestamp, clock);
        double travel = Math.Max(1, style.NoteTravelTimeMs * snapshot.Session.Speed);
        float intensity = (float)Math.Clamp(effects.Intensity, 0.1, 1.0);
        _visible.Clear();
        _visible.AddRange(snapshot.Chart.GetVisibleNotes(position, position + travel));

        // 1. Hold beams first (below ribbons, particles, and note flowers).
        foreach (var note in _visible)
        {
            if (note.Kind != PerformanceNoteKind.Hold || note.EndMs <= position)
                continue;
            float x = geometry.GetLaneX(note.Lane);
            float headY = geometry.GetNoteY(note.TimeMs, position, travel);
            float tailY = geometry.GetNoteY(note.EndMs, position, travel);
            bool active = note.TimeMs <= position &&
                ((snapshot.Session.ActiveLanes | snapshot.ManualLanes) & (1UL << (int)note.Lane)) != 0;
            DrawHoldBeam(skin, designScale, geometry.StrikeY, x, headY, tailY, active);
        }

        // 2. Chord sync ribbons.
        if (effects.SyncLines)
            DrawChords(geometry, position, travel, designScale, intensity);

        // 3. Judge points.
        DrawJudgePoints(geometry, designScale, skin);

        // 4. Hold particles BELOW pinned hold head flowers.
        ulong visibleHolds = 0;
        if (effects.HoldGlow)
        {
            foreach (var note in _visible)
            {
                if (note.Kind != PerformanceNoteKind.Hold || note.TimeMs > position || note.EndMs <= position)
                    continue;
                bool active = ((snapshot.Session.ActiveLanes | snapshot.ManualLanes) & (1UL << (int)note.Lane)) != 0;
                if (!active)
                    continue;
                visibleHolds |= 1UL << (int)note.Lane;
                if (skin.Reference is { } reference)
                    DrawReferenceHold(reference, geometry, designScale, note, position - note.TimeMs, frame.MonotonicTimestamp, clock, intensity);
            }
        }
        for (int i = 0; i < _heldEffects.Length; i++)
            if ((visibleHolds & (1UL << i)) == 0)
                _heldEffects[i] = null;

        // 5. Note sprites (hold head stays pinned at StrikeY while holding; full-size tail).
        float noteRadius = Math.Max(12f * (float)style.Layout.Scale, 60f * designScale);
        foreach (var note in _visible)
        {
            float x = geometry.GetLaneX(note.Lane);
            if (note.Kind == PerformanceNoteKind.Hold)
            {
                if (note.EndMs <= position)
                    continue;
                float headY = Math.Min(geometry.StrikeY, geometry.GetNoteY(note.TimeMs, position, travel));
                DrawNote(skin, noteRadius, PerformanceNoteKind.Hold, new(x, headY));
                if (note.EndMs <= position + travel)
                {
                    float tailY = geometry.GetNoteY(note.EndMs, position, travel);
                    DrawNote(skin, noteRadius, PerformanceNoteKind.Hold, new(x, tailY));
                }
            }
            else if (note.TimeMs > position)
            {
                float y = Math.Min(geometry.StrikeY, geometry.GetNoteY(note.TimeMs, position, travel));
                DrawNote(skin, noteRadius, PerformanceNoteKind.Tap, new(x, y));
            }
        }

        // 6. Hit bursts (Tap onset, Hold onset, and Hold tail completion).
        if (effects.HitBursts)
        {
            foreach (var hit in hits)
            {
                double age = clock.GetElapsedTime(hit.Timestamp, frame.MonotonicTimestamp).TotalMilliseconds;
                if (age >= 0)
                    DrawHit(skin, geometry, designScale, hit, age, intensity);
            }
        }

        // 7. Subtle key feedback halo + crisp keycap labels.
        DrawKeyFeedbackAndLabels(geometry, designScale, snapshot, skin, intensity);
    }

    private void DrawChords(InstrumentPlayfieldGeometry geometry, double position, double travel, float scale, float intensity)
    {
        for (int i = 0; i < _visible.Count;)
        {
            var head = _visible[i++];
            if (head.TimeMs <= position || head.SyncGroupId is null)
                continue;

            float left = geometry.GetLaneX(head.Lane);
            float right = left;
            while (i < _visible.Count && _visible[i].TimeMs == head.TimeMs)
            {
                float x = geometry.GetLaneX(_visible[i++].Lane);
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }

            if (right > left)
            {
                float y = Math.Min(geometry.StrikeY, geometry.GetNoteY(head.TimeMs, position, travel));
                _context.DrawLine(new(left, y), new(right, y),
                    Brush(Color.FromArgb(46, 255, 255, 209), intensity), Math.Max(4f, 24f * scale));
                _context.DrawLine(new(left, y), new(right, y),
                    Brush(Color.FromArgb(242, 255, 255, 209), intensity), Math.Max(3f, 16f * scale));
                _context.DrawLine(new(left + 6f * scale, y), new(right - 6f * scale, y),
                    Brush(Color.FromArgb(250, 255, 255, 255), intensity), Math.Max(1.2f, 2.8f * scale));
            }
        }
    }

    private void DrawNote(InstrumentSkin skin, float radius, PerformanceNoteKind kind, Vector2 center)
    {
        var texture = skin.GetTexture(kind == PerformanceNoteKind.Hold ? InstrumentSkinTexture.NoteHold : InstrumentSkinTexture.NoteTap);
        if (texture is not null)
        {
            DrawBitmap(texture, Around(center, radius));
            return;
        }

        var shape = new Ellipse(center, radius, radius);
        _context.FillEllipse(shape, Brush(kind == PerformanceNoteKind.Hold ? skin.Palette.Hold : skin.Palette.Primary));
        _context.DrawEllipse(shape, Brush(skin.Palette.Secondary), Math.Max(1, radius * 0.08f));
    }

    private void DrawJudgePoints(InstrumentPlayfieldGeometry geometry, float scale, InstrumentSkin skin)
    {
        for (int i = 0; i < 7; i++)
        {
            var center = geometry.GetStrikePoint((InstrumentLane)i);
            _context.DrawEllipse(new(center, 18f * scale, 18f * scale),
                Brush(Color.FromArgb(115, 255, 255, 255)), Math.Max(1f, 1.5f * scale));
            _context.FillEllipse(new(center, 13f * scale, 13f * scale), Brush(Color.White));
        }
    }

    private void DrawKeyFeedbackAndLabels(InstrumentPlayfieldGeometry geometry, float scale,
        InstrumentRenderSnapshot snapshot, InstrumentSkin skin, float intensity)
    {
        var effects = snapshot.Style.Effects;
        var keyLabels = snapshot.Style.KeyLabels;
        if (effects.ShowKeyLabels)
        {
            bool labelsChanged = Math.Abs(_labelScale - scale) > 0.002f;
            for (int i = 0; !labelsChanged && i < _labels.Length; i++)
            {
                string desired = i < keyLabels.Count ? keyLabels[i] : InstrumentRenderStyle.DefaultKeyLabels[i];
                if (!string.Equals(_labelTexts[i], desired, StringComparison.Ordinal))
                    labelsChanged = true;
            }

            if (labelsChanged)
            {
                using var format = _textFactory.CreateTextFormat("Segoe UI", null, FontWeight.SemiBold, FontStyle.Normal,
                    FontStretch.Normal, Math.Max(11f, 30f * scale), "");
                for (int i = 0; i < _labels.Length; i++)
                {
                    string desired = i < keyLabels.Count ? keyLabels[i] : InstrumentRenderStyle.DefaultKeyLabels[i];
                    _labels[i]?.Dispose();
                    _labels[i] = _textFactory.CreateTextLayout(desired, format, 1000, 1000);
                    _labelTexts[i] = desired;
                }
                _labelScale = scale;
            }
        }

        for (int i = 0; i < 7; i++)
        {
            var center = geometry.GetStrikePoint((InstrumentLane)i);
            ulong mask = 1UL << i;
            bool isManual = (snapshot.ManualLanes & mask) != 0;
            bool isActive = isManual || (snapshot.Session.ActiveLanes & mask) != 0;
            var glowColor = isManual ? Color.FromArgb(160, 120, 210, 255) : Color.FromArgb(180, 126, 227, 196);

            if (isActive)
                _context.FillEllipse(new(center, 48f * scale, 48f * scale), Brush(glowColor, 0.45f * intensity));

            if (effects.ShowKeyLabels && _labels[i] is { } label)
            {
                float centerY = center.Y + 56f * scale;
                float pad = 14f * scale;
                float w = label.Metrics.Width + 2f * pad;
                float h = label.Metrics.Height + pad * 0.6f;
                float left = center.X - w / 2f;
                float top = centerY - h / 2f;
                float corner = 8f * scale;
                var pill = new RoundedRectangle(new System.Drawing.RectangleF(left, top, w, h), corner, corner);

                if (isActive)
                {
                    float inflate = 3f * scale;
                    var halo = new RoundedRectangle(new System.Drawing.RectangleF(left - inflate, top - inflate, w + 2f * inflate, h + 2f * inflate),
                        corner + 2f * scale, corner + 2f * scale);
                    _context.FillRoundedRectangle(halo, Brush(glowColor, 0.55f));
                    _context.FillRoundedRectangle(pill, Brush(Color.FromArgb(245, 255, 255, 255)));
                    _context.DrawRoundedRectangle(pill, Brush(glowColor), Math.Max(1f, 1.5f * scale));
                }
                else
                {
                    _context.FillRoundedRectangle(pill, Brush(Color.FromArgb(209, 255, 255, 255)));
                }

                _context.DrawTextLayout(
                    new(center.X - label.Metrics.Width / 2f, centerY - label.Metrics.Height / 2f),
                    label, Brush(Color.FromArgb(255, 43, 61, 85)));
            }
        }
    }

    private ID2D1SolidColorBrush Brush(Color color, float opacity = 1)
    {
        _brush.Color = new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f * Math.Clamp(opacity, 0, 1));
        return _brush;
    }

    private void DrawBitmap(InstrumentSkinAsset? asset, RawRectF destination, float opacity = 1, RawRectF? source = null)
    {
        if (asset is null || destination.Right <= destination.Left || destination.Bottom <= destination.Top)
            return;
        _context.DrawBitmap(GetBitmap(asset), destination, Math.Clamp(opacity, 0, 1), InterpolationMode.Linear, source, null);
    }

    private unsafe ID2D1Bitmap1 GetBitmap(InstrumentSkinAsset asset)
    {
        if (_bitmaps.TryGetValue(asset, out var existing))
            return existing;

        fixed (byte* pointer = asset.PremultipliedBGRA)
        {
            var bitmap = _context.CreateBitmap(new SizeI(asset.Width, asset.Height), (nint)pointer, (uint)asset.Width * 4,
                new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96));
            _bitmaps.Add(asset, bitmap);
            return bitmap;
        }
    }

    private unsafe ID2D1Bitmap1 GetTintedBitmap(InstrumentSkinAsset asset, uint rgb)
    {
        var key = (asset, rgb);
        if (_tintedBitmaps.TryGetValue(key, out var existing))
            return existing;

        var src = asset.PremultipliedBGRA;
        byte[] tinted = new byte[src.Length];
        float tr = ((rgb >> 16) & 255) / 255f;
        float tg = ((rgb >> 8) & 255) / 255f;
        float tb = (rgb & 255) / 255f;
        for (int i = 0; i < src.Length; i += 4)
        {
            tinted[i] = (byte)Math.Clamp(MathF.Round(src[i] * tb), 0, 255);
            tinted[i + 1] = (byte)Math.Clamp(MathF.Round(src[i + 1] * tg), 0, 255);
            tinted[i + 2] = (byte)Math.Clamp(MathF.Round(src[i + 2] * tr), 0, 255);
            tinted[i + 3] = src[i + 3];
        }

        fixed (byte* pointer = tinted)
        {
            var bitmap = _context.CreateBitmap(new SizeI(asset.Width, asset.Height), (nint)pointer, (uint)asset.Width * 4,
                new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96));
            _tintedBitmaps.Add(key, bitmap);
            return bitmap;
        }
    }

    private static RawRectF Around(Vector2 point, float radius) =>
        new(point.X - radius, point.Y - radius, point.X + radius, point.Y + radius);

    private void DisposeBitmaps()
    {
        foreach (var bitmap in _bitmaps.Values)
            bitmap.Dispose();
        _bitmaps.Clear();
        foreach (var bitmap in _tintedBitmaps.Values)
            bitmap.Dispose();
        _tintedBitmaps.Clear();
        foreach (var bitmap in _holdBeamBitmaps.Values)
            bitmap.Dispose();
        _holdBeamBitmaps.Clear();
    }

    public void Dispose()
    {
        DisposeBitmaps();
        foreach (var label in _labels)
            label?.Dispose();
        _textFactory.Dispose();
        _brush.Dispose();
    }
}
