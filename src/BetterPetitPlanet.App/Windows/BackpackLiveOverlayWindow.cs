using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Automation.Modules.Backpack;

namespace BetterPetitPlanet.App.Windows;

/// <summary>
/// Full-client click-through, capture-excluded live overlay for Backpack Scanning.
/// Left side: frosted cocoa dashboard with shimmer bar, KPI tiles, and live feed.
/// Right side: animated corner-bracket slot boxes aligned over the 4x8 backpack grid.
/// </summary>
public sealed class BackpackLiveOverlayWindow : ClickThroughOverlayWindow
{
    private static readonly SolidColorBrush PanelBg = Freeze(new SolidColorBrush(Color.FromArgb(222, 24, 21, 19)));
    private static readonly SolidColorBrush CardBg = Freeze(new SolidColorBrush(Color.FromArgb(204, 38, 33, 30)));
    private static readonly SolidColorBrush PanelBorder = Freeze(new SolidColorBrush(Color.FromArgb(148, 244, 200, 93)));
    private static readonly SolidColorBrush TextPrimary = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush TextMuted = Freeze(new SolidColorBrush(Color.FromRgb(186, 176, 166)));
    private static readonly SolidColorBrush Gold = Freeze(new SolidColorBrush(Color.FromRgb(244, 200, 93)));
    private static readonly SolidColorBrush Cyan = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
    private static readonly SolidColorBrush CyanFill = Freeze(new SolidColorBrush(Color.FromArgb(38, 56, 189, 248)));
    private static readonly SolidColorBrush Green = Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153)));
    private static readonly SolidColorBrush GreenFill = Freeze(new SolidColorBrush(Color.FromArgb(30, 52, 211, 153)));
    private static readonly SolidColorBrush Amber = Freeze(new SolidColorBrush(Color.FromRgb(251, 146, 60)));
    private static readonly SolidColorBrush AmberFill = Freeze(new SolidColorBrush(Color.FromArgb(30, 251, 146, 60)));
    private static readonly SolidColorBrush TrackBg = Freeze(new SolidColorBrush(Color.FromArgb(56, 250, 247, 236)));

    private sealed record FeedEntry(string Name, string MethodTag, SolidColorBrush TagBrush, string Meta, double AddedAt);

    private readonly UILocalization _text;
    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly List<FeedEntry> _feed = [];
    private readonly Dictionary<(int Row, int Col), (BackpackSlotVisualState State, double ChangedAt)> _slotFlash = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private BackpackScanProgress? _latest;
    private bool _subscribed;

    public BackpackLiveOverlayWindow(UILocalization text)
    {
        _text = text;
        IsVisibleChanged += (_, _) => SyncAnimation();
        Closed += (_, _) => StopAnimation();
    }

    public void ResetSession()
    {
        _latest = null;
        _feed.Clear();
        _slotFlash.Clear();
        InvalidateVisual();
    }

    public void UpdateProgress(BackpackScanProgress progress)
    {
        double now = _clock.Elapsed.TotalSeconds;
        _latest = progress;
        if (progress.PageSlots is { Count: > 0 } slots)
        {
            foreach (var s in slots)
            {
                var key = (s.VisibleRow, s.Col);
                if (!_slotFlash.TryGetValue(key, out var prev) || prev.State != s.State)
                    _slotFlash[key] = (s.State, now);
            }
        }
        if (progress.ActiveSlot is { } slot && !string.IsNullOrWhiteSpace(slot.Label) &&
            slot.State is BackpackSlotVisualState.FastMatched or BackpackSlotVisualState.ClickOcr or BackpackSlotVisualState.Pending)
        {
            string tag = slot.State switch
            {
                BackpackSlotVisualState.FastMatched => _text.Get("UI.Overlay.Backpack.TagIcon"),
                BackpackSlotVisualState.ClickOcr => _text.Get("UI.Overlay.Backpack.TagOcr"),
                _ => _text.Get("UI.Overlay.Backpack.TagPending")
            };
            var brush = slot.State switch
            {
                BackpackSlotVisualState.FastMatched => Green,
                BackpackSlotVisualState.ClickOcr => Cyan,
                _ => Amber
            };
            string qty = slot.Quantity.HasValue ? $"x{slot.Quantity.Value}" : "";
            string tabName = _text.Get($"UI.Backpack.Tab.{slot.Tab}");
            string meta = string.IsNullOrEmpty(qty) ? tabName : $"{tabName} · {qty}";
            _feed.Insert(0, new FeedEntry(slot.Label, tag, brush, meta, now));
            if (_feed.Count > 8) _feed.RemoveRange(8, _feed.Count - 8);
        }
        SyncAnimation();
        InvalidateVisual();
    }

    private void SyncAnimation()
    {
        if (IsVisible && _latest is not null)
        {
            if (!_subscribed)
            {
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
        if (!IsVisible) { StopAnimation(); return; }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w < 320 || h < 200 || _latest is null) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double now = _clock.Elapsed.TotalSeconds;
        DrawDashboard(dc, w, h, dpi, now);
        DrawSlotBoxes(dc, w, h, now);
    }

    private void DrawDashboard(DrawingContext dc, double w, double h, double dpi, double now)
    {
        double pad = Math.Clamp(w * 0.018, 14, 28);
        double panelW = Math.Clamp(w * 0.30, 270, 420);
        double panelH = Math.Clamp(h * 0.70, 320, 580);
        double x = pad, y = (h - panelH) * 0.5;

        var borderPen = new Pen(PanelBorder, 1.1);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(PanelBg, borderPen, new Rect(x, y, panelW, panelH), 14, 14);

        double cy = y + 18;
        var dotCenter = new Point(x + 22, cy + 9);
        double ripple = (now * 0.85) % 1.0;
        byte rippleA = (byte)(150 * (1.0 - ripple));
        var ripplePen = new Pen(Freeze(new SolidColorBrush(Color.FromArgb(rippleA, 56, 189, 248))), 1.2);
        ripplePen.Freeze();
        dc.DrawEllipse(null, ripplePen, dotCenter, 3.6 + ripple * 6.5, 3.6 + ripple * 6.5);
        dc.DrawEllipse(Cyan, null, dotCenter, 3.8, 3.8);

        string tabLabel = _latest!.CurrentTab.HasValue
            ? _text.Get($"UI.Backpack.Tab.{_latest.CurrentTab.Value}")
            : _text.Get("UI.Backpack.Stage.Opening");
        string title = _text.Get("UI.Overlay.Backpack.Title", ("tab", tabLabel));
        dc.DrawText(MakeText(title, 13.5, TextPrimary, dpi, FontWeights.SemiBold, panelW - 56), new Point(x + 36, cy));
        cy += 24;

        string stage = _text.Get($"UI.Backpack.Stage.{_latest.Stage}");
        dc.DrawText(MakeText(stage, 11, TextMuted, dpi, FontWeights.Normal, panelW - 36), new Point(x + 18, cy));
        cy += 22;

        // Smooth sinusoidal shimmer progress track
        double trackW = panelW - 36;
        dc.DrawRoundedRectangle(TrackBg, null, new Rect(x + 18, cy, trackW, 4), 2, 2);
        double barW = trackW * 0.34;
        double eased = 0.5 - 0.5 * Math.Cos(((now / 1.8) % 1.0) * Math.PI * 2.0);
        var shimmer = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        shimmer.GradientStops.Add(new GradientStop(Color.FromArgb(40, 244, 200, 93), 0));
        shimmer.GradientStops.Add(new GradientStop(Color.FromRgb(244, 200, 93), 0.5));
        shimmer.GradientStops.Add(new GradientStop(Color.FromArgb(40, 244, 200, 93), 1));
        shimmer.Freeze();
        dc.DrawRoundedRectangle(shimmer, null, new Rect(x + 18 + (trackW - barW) * eased, cy, barW, 4), 2, 2);
        cy += 16;

        double kpiW = (trackW - 16) / 3.0;
        DrawKpi(dc, x + 18, cy, kpiW, _text.Get("UI.Overlay.Backpack.Identified"), _latest.IdentifiedSlots.ToString(), Green, dpi);
        DrawKpi(dc, x + 18 + kpiW + 8, cy, kpiW, _text.Get("UI.Overlay.Backpack.Pending"), _latest.UnknownSlots.ToString(), Amber, dpi);
        DrawKpi(dc, x + 18 + (kpiW + 8) * 2, cy, kpiW, _text.Get("UI.Overlay.Backpack.Pages"), _latest.PagesCaptured.ToString(), Cyan, dpi);
        cy += 58;

        dc.DrawText(MakeText(_text.Get("UI.Overlay.Backpack.LiveFeed"), 11, Gold, dpi, FontWeights.SemiBold), new Point(x + 18, cy));
        cy += 20;

        const double rowH = 38;
        int maxRows = Math.Max(1, (int)((y + panelH - cy - 16) / (rowH + 6)));
        for (int i = 0; i < Math.Min(_feed.Count, maxRows); i++)
        {
            var entry = _feed[i];
            double age = Math.Clamp((now - entry.AddedAt) / 0.24, 0, 1);
            double slideX = (1.0 - Math.Pow(1.0 - age, 3)) * 0 + (1.0 - age) * 14.0;
            var rowRect = new Rect(x + 18 + slideX, cy, trackW - slideX, rowH);
            dc.DrawRoundedRectangle(CardBg, null, rowRect, 8, 8);
            dc.DrawRoundedRectangle(entry.TagBrush, null, new Rect(rowRect.X, rowRect.Y + 6, 3, rowH - 12), 1.5, 1.5);

            var tagFt = MakeText(entry.MethodTag, 9.5, entry.TagBrush, dpi, FontWeights.SemiBold);
            double tagW = tagFt.Width + 10;
            var tagRect = new Rect(rowRect.Right - tagW - 8, cy + 9, tagW, 20);
            var tagPen = new Pen(entry.TagBrush, 0.9);
            tagPen.Freeze();
            dc.DrawRoundedRectangle(PanelBg, tagPen, tagRect, 4, 4);
            dc.DrawText(tagFt, new Point(tagRect.X + 5, tagRect.Y + 3));

            double textW = Math.Max(40, rowRect.Width - tagW - 28);
            dc.DrawText(MakeText(entry.Name, 11.5, TextPrimary, dpi, FontWeights.SemiBold, textW), new Point(rowRect.X + 10, cy + 4));
            dc.DrawText(MakeText(entry.Meta, 9.5, TextMuted, dpi, FontWeights.Normal, textW), new Point(rowRect.X + 10, cy + 20));
            cy += rowH + 6;
        }
    }

    private void DrawKpi(DrawingContext dc, double x, double y, double w, string label, string value, Brush accent, double dpi)
    {
        dc.DrawRoundedRectangle(CardBg, null, new Rect(x, y, w, 46), 8, 8);
        dc.DrawText(MakeText(label, 9.5, TextMuted, dpi, FontWeights.Normal, w - 16), new Point(x + 10, y + 6));
        dc.DrawText(MakeText(value, 15.5, accent, dpi, FontWeights.Bold, w - 16), new Point(x + 10, y + 21));
    }

    private void DrawSlotBoxes(DrawingContext dc, double w, double h, double now)
    {
        var slots = _latest!.PageSlots;
        if (slots is null || slots.Count == 0) return;

        double pulse = 0.5 + 0.5 * Math.Sin(now * 6.0);
        foreach (var slot in slots)
        {
            if (slot.State == BackpackSlotVisualState.Empty) continue;
            double x = Math.Clamp(slot.X, 0, 1) * w;
            double y = Math.Clamp(slot.Y, 0, 1) * h;
            double bw = Math.Clamp(slot.Width, 0, 1) * w;
            double bh = Math.Clamp(slot.Height, 0, 1) * h;
            if (bw < 6 || bh < 6) continue;

            var (stroke, fill, dashed) = slot.State switch
            {
                BackpackSlotVisualState.Scanning => (Cyan, CyanFill, false),
                BackpackSlotVisualState.ClickOcr => (Cyan, GreenFill, false),
                BackpackSlotVisualState.FastMatched => (Green, GreenFill, false),
                _ => (Amber, AmberFill, true)
            };

            var rect = new Rect(x, y, bw, bh);
            var pen = new Pen(stroke, slot.State == BackpackSlotVisualState.Scanning ? 1.6 : 1.1);
            if (dashed) pen.DashStyle = new DashStyle([4, 3], (now * 14.0) % 7.0);
            pen.Freeze();
            dc.DrawRectangle(fill, pen, rect);

            double cl = Math.Clamp(Math.Min(bw, bh) * 0.24, 5, 15);
            var cornerPen = new Pen(stroke, 2.2 + (slot.State == BackpackSlotVisualState.Scanning ? pulse * 0.7 : 0))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            cornerPen.Freeze();
            DrawCorner(dc, cornerPen, x, y, cl, cl);
            DrawCorner(dc, cornerPen, x + bw, y, -cl, cl);
            DrawCorner(dc, cornerPen, x, y + bh, cl, -cl);
            DrawCorner(dc, cornerPen, x + bw, y + bh, -cl, -cl);
        }
    }

    private static void DrawCorner(DrawingContext dc, Pen pen, double x, double y, double dx, double dy)
    {
        dc.DrawLine(pen, new Point(x, y), new Point(x + dx, y));
        dc.DrawLine(pen, new Point(x, y), new Point(x, y + dy));
    }

    private FormattedText MakeText(string text, double size, Brush brush, double dpi, FontWeight weight, double maxW = 600) =>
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
