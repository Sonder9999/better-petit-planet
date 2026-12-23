using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace BetterPetitPlanet.App.Windows;

public readonly record struct LiveOverlayBox(
    double LeftNorm, double TopNorm, double WidthNorm, double HeightNorm,
    string Label, Color Accent, bool IsDashed = false);

public sealed record LiveOverlayHudState(
    string ModuleTitle,
    string PrimaryLine,
    string? SecondaryLine,
    string StopHint,
    Color Accent,
    IReadOnlyList<LiveOverlayBox> Boxes)
{
    internal const double MarginDip = 16;
    internal double CapsuleHeightDip => string.IsNullOrWhiteSpace(SecondaryLine) ? 54 : 70;

    internal bool SameCapsule(LiveOverlayHudState other) => ModuleTitle == other.ModuleTitle &&
        PrimaryLine == other.PrimaryLine && SecondaryLine == other.SecondaryLine &&
        StopHint == other.StopHint && Accent == other.Accent;
}

/// <summary>
/// Full-client click-through, capture-excluded overlay rendering:
/// 1) 60fps exponentially smoothed detection boxes with animated corner brackets and confidence pills;
/// 2) Sleek bottom-left floating automation status capsule with sonar breathing ring and F12 stop keycap.
/// </summary>
public sealed class LiveAutomationOverlayWindow : ClickThroughOverlayWindow
{
    private static readonly SolidColorBrush HudBg = Freeze(new SolidColorBrush(Color.FromArgb(224, 24, 21, 19)));
    private static readonly SolidColorBrush PillBg = Freeze(new SolidColorBrush(Color.FromArgb(215, 24, 21, 19)));
    private static readonly SolidColorBrush KeycapBg = Freeze(new SolidColorBrush(Color.FromArgb(180, 52, 46, 42)));
    private static readonly SolidColorBrush TextPrimary = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush TextMuted = Freeze(new SolidColorBrush(Color.FromRgb(186, 176, 166)));

    // Quantize animated strokes so their cache stays finite regardless of frame time.
    private const int Phases = 32;
    private sealed class AccentPaint
    {
        public readonly SolidColorBrush Stroke, Fill;
        public readonly Pen Border, Pill, Capsule;
        public readonly Pen[] Halo = new Pen[Phases], Corners = new Pen[Phases],
            Dashes = new Pen[Phases], Ripple = new Pen[Phases];

        public AccentPaint(Color color)
        {
            SolidColorBrush Tint(byte alpha) => Freeze(new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B)));
            Stroke = Freeze(new SolidColorBrush(color));
            Fill = Tint(26);
            Border = Freeze(new Pen(Stroke, 1.4));
            Pill = Freeze(new Pen(Stroke, 0.9));
            Capsule = Freeze(new Pen(Tint(150), 1.1));
            for (int i = 0; i < Phases; i++)
            {
                double t = i / (Phases - 1.0);
                Halo[i] = Freeze(new Pen(Tint((byte)(55 + t * 45)), 4));
                Corners[i] = Freeze(new Pen(Stroke, 2.3 + t * 0.6)
                    { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
                Dashes[i] = Freeze(new Pen(Stroke, 1.3) { DashStyle = new DashStyle([4, 3], i * 7.0 / Phases) });
                Ripple[i] = Freeze(new Pen(Tint((byte)(155 * (1 - t))), 1.3));
            }
        }
    }

    private sealed class SmoothedBox
    {
        public double X, Y, W, H;
        public DrawingGroup? LabelDrawing;
        public readonly TranslateTransform LabelPosition = new();
    }

    private readonly Dictionary<Color, AccentPaint> _paints = [];
    private DrawingGroup? _capsule;
    private double _drawingDpi, _drawingWidth, _drawingHeight;
    internal bool IsAnimating => _subscribed;
    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<SmoothedBox> _smoothed = [];
    private LiveOverlayHudState? _state;
    private double _lastFrameSec;
    private bool _subscribed;

    public LiveAutomationOverlayWindow()
    {
        IsVisibleChanged += (_, _) => SyncAnimation();
        Closed += (_, _) => StopAnimation();
    }

    public void UpdateState(LiveOverlayHudState? state)
    {
        if (ReferenceEquals(state, _state)) return;
        bool sameCapsule = state is not null && _state is not null && state.SameCapsule(_state);
        if (!sameCapsule) _capsule = null;
        int count = state?.Boxes.Count ?? 0;
        bool reset = count != _smoothed.Count;
        bool changed = !sameCapsule || reset;
        if (reset) _smoothed.Clear();
        if (state is not null)
        {
            CachePaint(state.Accent);
            for (int i = 0; i < count; i++)
            {
                var box = state.Boxes[i];
                CachePaint(box.Accent);
                if (reset)
                    _smoothed.Add(new SmoothedBox { X = box.LeftNorm, Y = box.TopNorm, W = box.WidthNorm, H = box.HeightNorm });
                else
                {
                    var previous = _state!.Boxes[i];
                    if (previous.Label != box.Label || previous.Accent != box.Accent) _smoothed[i].LabelDrawing = null;
                    changed |= previous != box;
                }
            }
        }
        _state = state;
        SyncAnimation();
        if (changed) InvalidateVisual();
    }

    private void CachePaint(Color color)
    {
        if (!_paints.ContainsKey(color)) _paints.Add(color, new AccentPaint(color));
    }

    private void SyncAnimation()
    {
        if (IsVisible && _smoothed.Count > 0)
        {
            if (!_subscribed)
            {
                _lastFrameSec = _clock.Elapsed.TotalSeconds;
                CompositionTarget.Rendering += OnRenderTick;
                _subscribed = true;
            }
        }
        else
        {
            StopAnimation();
        }
    }

    private void StopAnimation()
    {
        if (_subscribed)
        {
            CompositionTarget.Rendering -= OnRenderTick;
            _subscribed = false;
        }
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _state is null) { StopAnimation(); return; }
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrameSec, 0.001, 0.08);
        _lastFrameSec = now;
        SmoothBoxes(_state.Boxes, dt);
        InvalidateVisual();
    }

    private void SmoothBoxes(IReadOnlyList<LiveOverlayBox> targets, double dt)
    {
        double alpha = 1.0 - Math.Exp(-18.0 * dt);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            var s = _smoothed[i];
            bool jump = Math.Abs(t.LeftNorm - s.X) > 0.14 || Math.Abs(t.TopNorm - s.Y) > 0.14;
            double k = jump ? 1.0 : alpha;
            s.X += (t.LeftNorm - s.X) * k;
            s.Y += (t.TopNorm - s.Y) * k;
            s.W += (t.WidthNorm - s.W) * k;
            s.H += (t.HeightNorm - s.H) * k;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_state is null) return;
        double w = ActualWidth, h = ActualHeight;
        if (w < 120 || h < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_drawingDpi != dpi || _drawingWidth != w || _drawingHeight != h)
        {
            if (_drawingDpi != dpi)
                foreach (var box in _smoothed) box.LabelDrawing = null;
            _drawingDpi = dpi;
            _drawingWidth = w;
            _drawingHeight = h;
            _capsule = null;
        }
        double now = _clock.Elapsed.TotalSeconds;
        if (_smoothed.Count > 0) DrawDetectionBoxes(dc, w, h, dpi, now, _state.Boxes);
        var paint = _paints[_state.Accent];
        _capsule ??= BuildCapsule(w, h, dpi, _state, paint);
        dc.DrawDrawing(_capsule);
        if (_smoothed.Count > 0)
        {
            double ripple = (now * 0.85) % 1.0;
            double radius = 3.6 + ripple * 7;
            var dot = new Point(LiveOverlayHudState.MarginDip + 20, CapsuleTop(h, _state) + 20);
            dc.DrawEllipse(null, paint.Ripple[(int)(ripple * Phases)], dot, radius, radius);
        }
    }

    private void DrawDetectionBoxes(DrawingContext dc, double w, double h, double dpi, double now,
        IReadOnlyList<LiveOverlayBox> boxes)
    {
        int pulse = (int)Math.Round((0.5 + 0.5 * Math.Sin(now * 5.2)) * (Phases - 1));
        int dash = (int)((now * 16.0 % 7.0) * Phases / 7.0);
        for (int i = 0; i < _smoothed.Count; i++)
        {
            var box = _smoothed[i];
            var target = boxes[i];
            double x = Math.Clamp(box.X, 0, 1) * w;
            double y = Math.Clamp(box.Y, 0, 1) * h;
            double bw = Math.Clamp(box.W, 0, 1) * w;
            double bh = Math.Clamp(box.H, 0, 1) * h;
            if (bw < 4 || bh < 4) continue;

            var paint = _paints[target.Accent];
            var rect = new Rect(x, y, bw, bh);
            dc.DrawRoundedRectangle(null, paint.Halo[pulse], rect, 4, 4);
            dc.DrawRoundedRectangle(paint.Fill, target.IsDashed ? paint.Dashes[dash] : paint.Border, rect, 3, 3);
            double cl = Math.Clamp(Math.Min(bw, bh) * 0.25, 6, 20);
            var cornerPen = paint.Corners[pulse];
            DrawCorner(dc, cornerPen, x, y, cl, cl);
            DrawCorner(dc, cornerPen, x + bw, y, -cl, cl);
            DrawCorner(dc, cornerPen, x, y + bh, cl, -cl);
            DrawCorner(dc, cornerPen, x + bw, y + bh, -cl, -cl);

            if (!string.IsNullOrWhiteSpace(target.Label))
            {
                box.LabelDrawing ??= BuildLabel(target.Label, paint, dpi);
                double ph = box.LabelDrawing.Bounds.Height;
                box.LabelPosition.X = x;
                box.LabelPosition.Y = y - ph - 4 >= 4 ? y - ph - 4 : y + bh + 4;
                dc.PushTransform(box.LabelPosition);
                dc.DrawDrawing(box.LabelDrawing);
                dc.Pop();
            }
        }
    }

    private DrawingGroup BuildLabel(string label, AccentPaint paint, double dpi)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            var ft = MakeText(label, 10.5, TextPrimary, dpi, FontWeights.SemiBold, 220);
            dc.DrawRoundedRectangle(PillBg, paint.Pill, new Rect(0, 0, ft.Width + 12, ft.Height + 4), 5, 5);
            dc.DrawText(ft, new Point(6, 2));
        }
        return Freeze(drawing);
    }

    private static double CapsuleTop(double h, LiveOverlayHudState state) =>
        Math.Max(LiveOverlayHudState.MarginDip, h - state.CapsuleHeightDip - LiveOverlayHudState.MarginDip);

    private DrawingGroup BuildCapsule(double w, double h, double dpi, LiveOverlayHudState state, AccentPaint paint)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            DrawStatusCapsule(dc, w, h, dpi, state, paint);
        }
        return Freeze(drawing);
    }

    private void DrawStatusCapsule(DrawingContext dc, double w, double h, double dpi, LiveOverlayHudState state, AccentPaint paint)
    {
        var accentBrush = paint.Stroke;
        double maxWidth = Math.Min(390, w - 2 * LiveOverlayHudState.MarginDip);
        double lineWidth = Math.Min(340, maxWidth - 46);
        var stopFt = MakeText(state.StopHint, 10, TextMuted, dpi, FontWeights.SemiBold, Math.Min(110, maxWidth * 0.4));
        var titleFt = MakeText(state.ModuleTitle, 11, accentBrush, dpi, FontWeights.SemiBold, Math.Min(220, lineWidth - stopFt.Width - 28));
        var line1Ft = MakeText(state.PrimaryLine, 12.5, TextPrimary, dpi, FontWeights.SemiBold, lineWidth);
        var line2Ft = string.IsNullOrWhiteSpace(state.SecondaryLine)
            ? null
            : MakeText(state.SecondaryLine, 10.5, TextMuted, dpi, FontWeights.Normal, lineWidth);

        double contentW = Math.Max(titleFt.Width + stopFt.Width + 28, Math.Max(line1Ft.Width, line2Ft?.Width ?? 0));
        double capW = Math.Min(maxWidth, Math.Max(224, contentW + 46));
        double capH = state.CapsuleHeightDip;
        double x = LiveOverlayHudState.MarginDip;
        double y = CapsuleTop(h, state);
        var rect = new Rect(x, y, capW, capH);
        dc.DrawRoundedRectangle(HudBg, paint.Capsule, rect, 12, 12);

        // Left luminous accent bar
        dc.DrawRoundedRectangle(accentBrush, null, new Rect(x + 1, y + 10, 3.2, capH - 20), 1.6, 1.6);

        dc.DrawEllipse(accentBrush, null, new Point(x + 20, y + 20), 3.8, 3.8);

        // Header row: module title + F12 stop keycap badge
        dc.DrawText(titleFt, new Point(x + 33, y + 11));
        double keyW = stopFt.Width + 12, keyH = stopFt.Height + 4;
        var keyRect = new Rect(rect.Right - keyW - 10, y + 9, keyW, keyH);
        dc.DrawRoundedRectangle(KeycapBg, null, keyRect, 5, 5);
        dc.DrawText(stopFt, new Point(keyRect.X + 6, keyRect.Y + 2));

        // Primary & optional secondary status lines
        dc.DrawText(line1Ft, new Point(x + 33, y + 28));
        if (line2Ft is not null)
            dc.DrawText(line2Ft, new Point(x + 33, y + 47));
    }

    private static void DrawCorner(DrawingContext dc, Pen pen, double x, double y, double dx, double dy)
    {
        dc.DrawLine(pen, new Point(x, y), new Point(x + dx, y));
        dc.DrawLine(pen, new Point(x, y), new Point(x, y + dy));
    }

    private FormattedText MakeText(string text, double size, Brush brush, double dpi, FontWeight weight, double maxW) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, _typeface, size, brush, dpi)
        {
            MaxTextWidth = Math.Max(20, maxW),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
