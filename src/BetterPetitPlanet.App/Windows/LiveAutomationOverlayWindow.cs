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
    IReadOnlyList<LiveOverlayBox> Boxes);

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

    private sealed class SmoothedBox
    {
        public double X, Y, W, H;
        public string Label = string.Empty;
        public Color Accent;
        public bool IsDashed;
    }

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
        _state = state;
        if (state is null)
            _smoothed.Clear();
        SyncAnimation();
        InvalidateVisual();
    }

    private void SyncAnimation()
    {
        if (IsVisible && _state is not null)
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
        if (targets.Count != _smoothed.Count)
        {
            _smoothed.Clear();
            foreach (var b in targets)
            {
                _smoothed.Add(new SmoothedBox
                {
                    X = b.LeftNorm, Y = b.TopNorm, W = b.WidthNorm, H = b.HeightNorm,
                    Label = b.Label, Accent = b.Accent, IsDashed = b.IsDashed
                });
            }
            return;
        }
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
            s.Label = t.Label;
            s.Accent = t.Accent;
            s.IsDashed = t.IsDashed;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_state is null) return;
        double w = ActualWidth, h = ActualHeight;
        if (w < 120 || h < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double now = _clock.Elapsed.TotalSeconds;
        DrawDetectionBoxes(dc, w, h, dpi, now);
        DrawStatusCapsule(dc, w, h, dpi, now, _state);
    }

    private void DrawDetectionBoxes(DrawingContext dc, double w, double h, double dpi, double now)
    {
        double pulse = 0.5 + 0.5 * Math.Sin(now * 5.2);
        foreach (var box in _smoothed)
        {
            double x = Math.Clamp(box.X, 0, 1) * w;
            double y = Math.Clamp(box.Y, 0, 1) * h;
            double bw = Math.Clamp(box.W, 0, 1) * w;
            double bh = Math.Clamp(box.H, 0, 1) * h;
            if (bw < 4 || bh < 4) continue;

            var c = box.Accent;
            var strokeBrush = Freeze(new SolidColorBrush(c));
            var fillBrush = Freeze(new SolidColorBrush(Color.FromArgb(26, c.R, c.G, c.B)));
            var haloBrush = Freeze(new SolidColorBrush(Color.FromArgb((byte)(55 + pulse * 45), c.R, c.G, c.B)));

            var rect = new Rect(x, y, bw, bh);
            var haloPen = new Pen(haloBrush, 4.0);
            haloPen.Freeze();
            dc.DrawRoundedRectangle(null, haloPen, rect, 4, 4);

            var borderPen = new Pen(strokeBrush, box.IsDashed ? 1.3 : 1.4);
            if (box.IsDashed) borderPen.DashStyle = new DashStyle([4, 3], (now * 16.0) % 7.0);
            borderPen.Freeze();
            dc.DrawRoundedRectangle(fillBrush, borderPen, rect, 3, 3);

            // Animated breathing tech-corner brackets
            double cl = Math.Clamp(Math.Min(bw, bh) * 0.25, 6, 20);
            var cornerPen = new Pen(strokeBrush, 2.3 + pulse * 0.6)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            cornerPen.Freeze();
            DrawCorner(dc, cornerPen, x, y, cl, cl);
            DrawCorner(dc, cornerPen, x + bw, y, -cl, cl);
            DrawCorner(dc, cornerPen, x, y + bh, cl, -cl);
            DrawCorner(dc, cornerPen, x + bw, y + bh, -cl, -cl);

            if (!string.IsNullOrWhiteSpace(box.Label))
            {
                var ft = MakeText(box.Label, 10.5, TextPrimary, dpi, FontWeights.SemiBold, 220);
                double pw = ft.Width + 12, ph = ft.Height + 4;
                double py = y - ph - 4 >= 4 ? y - ph - 4 : y + bh + 4;
                var pillPen = new Pen(strokeBrush, 0.9);
                pillPen.Freeze();
                dc.DrawRoundedRectangle(PillBg, pillPen, new Rect(x, py, pw, ph), 5, 5);
                dc.DrawText(ft, new Point(x + 6, py + 2));
            }
        }
    }

    private void DrawStatusCapsule(DrawingContext dc, double w, double h, double dpi, double now, LiveOverlayHudState state)
    {
        var accent = state.Accent;
        var accentBrush = Freeze(new SolidColorBrush(accent));
        var borderBrush = Freeze(new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B)));

        var titleFt = MakeText(state.ModuleTitle, 11, accentBrush, dpi, FontWeights.SemiBold, 220);
        var line1Ft = MakeText(state.PrimaryLine, 12.5, TextPrimary, dpi, FontWeights.SemiBold, 340);
        var line2Ft = string.IsNullOrWhiteSpace(state.SecondaryLine)
            ? null
            : MakeText(state.SecondaryLine, 10.5, TextMuted, dpi, FontWeights.Normal, 340);
        var stopFt = MakeText(state.StopHint, 10, TextMuted, dpi, FontWeights.SemiBold, 110);

        double contentW = Math.Max(titleFt.Width + stopFt.Width + 28, Math.Max(line1Ft.Width, line2Ft?.Width ?? 0));
        double capW = Math.Clamp(contentW + 46, 224, Math.Min(390, w - 32));
        double capH = line2Ft is null ? 54 : 70;
        double x = 16;
        double y = Math.Max(16, h - capH - 16);
        var rect = new Rect(x, y, capW, capH);

        var borderPen = new Pen(borderBrush, 1.1);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(HudBg, borderPen, rect, 12, 12);

        // Left luminous accent bar
        dc.DrawRoundedRectangle(accentBrush, null, new Rect(x + 1, y + 10, 3.2, capH - 20), 1.6, 1.6);

        // Expanding sonar ring + breathing status dot
        var dot = new Point(x + 20, y + 20);
        double ripple = (now * 0.85) % 1.0;
        byte rippleA = (byte)(155 * (1.0 - ripple));
        var ripplePen = new Pen(Freeze(new SolidColorBrush(Color.FromArgb(rippleA, accent.R, accent.G, accent.B))), 1.3);
        ripplePen.Freeze();
        dc.DrawEllipse(null, ripplePen, dot, 3.6 + ripple * 7.0, 3.6 + ripple * 7.0);
        dc.DrawEllipse(accentBrush, null, dot, 3.8, 3.8);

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
