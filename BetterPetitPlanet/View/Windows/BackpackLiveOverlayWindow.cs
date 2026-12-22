using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.GameTask.Backpack;

namespace BetterPetitPlanet.View.Windows;

/// <summary>
/// Transparent, click-through, capture-excluded full-client overlay for live Backpack Scanning.
/// Left side: translucent cocoa recognition dashboard with live feed.
/// Right side: tech-corner ROI detection boxes aligned directly over the 4x8 backpack grid slots.
/// </summary>
public sealed class BackpackLiveOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private static readonly SolidColorBrush PanelBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(212, 26, 22, 20)));
    private static readonly SolidColorBrush CardBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(200, 38, 33, 30)));
    private static readonly SolidColorBrush PanelBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(140, 244, 200, 93)));
    private static readonly SolidColorBrush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(182, 172, 162)));
    private static readonly SolidColorBrush GoldBrush = Freeze(new SolidColorBrush(Color.FromRgb(244, 200, 93)));
    private static readonly SolidColorBrush CyanBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
    private static readonly SolidColorBrush CyanFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(42, 56, 189, 248)));
    private static readonly SolidColorBrush GreenBrush = Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153)));
    private static readonly SolidColorBrush GreenFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(30, 52, 211, 153)));
    private static readonly SolidColorBrush AmberBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 146, 60)));
    private static readonly SolidColorBrush AmberFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(30, 251, 146, 60)));

    private sealed record FeedEntry(string Name, string MethodTag, Brush TagBrush, string Meta);

    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly List<FeedEntry> _feed = [];
    private readonly DispatcherTimer _animTimer;
    private BackpackScanProgress? _latest;
    private double _animPhase;

    public BackpackLiveOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true;

        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible)
            {
                _animTimer.Stop();
                return;
            }
            _animPhase = (_animPhase + 0.05) % 1.0;
            InvalidateVisual();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { if (!_animTimer.IsEnabled) _animTimer.Start(); }
            else _animTimer.Stop();
        };
        Closed += (_, _) => _animTimer.Stop();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        exStyle |= WsExToolWindow | WsExNoActivate | WsExTransparent;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle));
        SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    public void ResetSession()
    {
        _latest = null;
        _feed.Clear();
        InvalidateVisual();
    }

    public void UpdateProgress(BackpackScanProgress progress)
    {
        _latest = progress;
        if (progress.ActiveSlot is { } slot && !string.IsNullOrWhiteSpace(slot.Label) &&
            slot.State is BackpackSlotVisualState.FastMatched or BackpackSlotVisualState.ClickOcr or BackpackSlotVisualState.Pending)
        {
            string tag = slot.State switch
            {
                BackpackSlotVisualState.FastMatched => "图标直出",
                BackpackSlotVisualState.ClickOcr => "点击OCR",
                _ => "待补充"
            };
            Brush brush = slot.State switch
            {
                BackpackSlotVisualState.FastMatched => GreenBrush,
                BackpackSlotVisualState.ClickOcr => CyanBrush,
                _ => AmberBrush
            };
            string qty = slot.Quantity.HasValue ? $"x{slot.Quantity.Value}" : "";
            string star = slot.Rating != StarRating.None ? $" {(int)slot.Rating}星" : "";
            string meta = $"{BackpackScanner.TabLabel(slot.Tab)} {qty}{star}".Trim();
            _feed.Insert(0, new FeedEntry(slot.Label, tag, brush, meta));
            if (_feed.Count > 8) _feed.RemoveRange(8, _feed.Count - 8);
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 320 || h < 200 || _latest is null) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double pulse = 0.5 + 0.5 * Math.Sin(_animPhase * Math.PI * 2.0);

        DrawLeftDashboard(dc, w, h, dpi, pulse);
        DrawRightSlotBoxes(dc, w, h, dpi, pulse);
    }

    private void DrawLeftDashboard(DrawingContext dc, double w, double h, double dpi, double pulse)
    {
        double pad = Math.Clamp(w * 0.018, 14, 28);
        double panelW = Math.Clamp(w * 0.34, 280, 460);
        double panelH = Math.Clamp(h * 0.72, 340, 620);
        double x = pad;
        double y = (h - panelH) * 0.5;

        var borderPen = new Pen(PanelBorderBrush, 1.2);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(PanelBgBrush, borderPen, new Rect(x, y, panelW, panelH), 14, 14);

        // Header
        double cy = y + 18;
        dc.DrawEllipse(CyanBrush, null, new Point(x + 22, cy + 9), 4.2 + pulse * 1.4, 4.2 + pulse * 1.4);
        string tabName = _latest!.CurrentTab.HasValue ? BackpackScanner.TabLabel(_latest.CurrentTab.Value) : "准备中";
        var titleFt = MakeText($"背包实时扫描 · {tabName}", 14, TextPrimaryBrush, dpi, FontWeights.SemiBold, panelW - 56);
        dc.DrawText(titleFt, new Point(x + 34, cy));
        cy += 24;

        var subFt = MakeText($"{_latest.Stage} · {_latest.Detail}", 11.5, TextMutedBrush, dpi, FontWeights.Normal, panelW - 36);
        dc.DrawText(subFt, new Point(x + 18, cy));
        cy += 24;

        // Animated progress bar accent
        var barBg = Freeze(new SolidColorBrush(Color.FromArgb(60, 250, 247, 236)));
        dc.DrawRoundedRectangle(barBg, null, new Rect(x + 18, cy, panelW - 36, 4), 2, 2);
        double barW = (panelW - 36) * 0.32;
        double barX = x + 18 + ((panelW - 36) - barW) * _animPhase;
        dc.DrawRoundedRectangle(GoldBrush, null, new Rect(barX, cy, barW, 4), 2, 2);
        cy += 16;

        // 3 compact KPI tiles
        double kpiW = (panelW - 36 - 16) / 3.0;
        DrawKpi(dc, x + 18, cy, kpiW, "已识别", _latest.IdentifiedSlots.ToString(), GreenBrush, dpi);
        DrawKpi(dc, x + 18 + kpiW + 8, cy, kpiW, "待补充", _latest.UnknownSlots.ToString(), AmberBrush, dpi);
        DrawKpi(dc, x + 18 + (kpiW + 8) * 2, cy, kpiW, "扫描页", _latest.PagesCaptured.ToString(), CyanBrush, dpi);
        cy += 58;

        var feedTitle = MakeText("实时识别流", 11.5, GoldBrush, dpi, FontWeights.SemiBold);
        dc.DrawText(feedTitle, new Point(x + 18, cy));
        cy += 22;

        double rowH = 38;
        int maxRows = Math.Max(1, (int)((y + panelH - cy - 18) / (rowH + 6)));
        for (int i = 0; i < Math.Min(_feed.Count, maxRows); i++)
        {
            var entry = _feed[i];
            var rowRect = new Rect(x + 18, cy, panelW - 36, rowH);
            dc.DrawRoundedRectangle(CardBgBrush, null, rowRect, 8, 8);

            var tagFt = MakeText(entry.MethodTag, 10, entry.TagBrush, dpi, FontWeights.SemiBold);
            double tagW = tagFt.Width + 10;
            var tagRect = new Rect(rowRect.Right - tagW - 8, cy + 9, tagW, 20);
            var tagPen = new Pen(entry.TagBrush, 0.9);
            tagPen.Freeze();
            dc.DrawRoundedRectangle(PanelBgBrush, tagPen, tagRect, 4, 4);
            dc.DrawText(tagFt, new Point(tagRect.X + 5, tagRect.Y + 3));

            var nameFt = MakeText(entry.Name, 12, TextPrimaryBrush, dpi, FontWeights.SemiBold, rowRect.Width - tagW - 26);
            dc.DrawText(nameFt, new Point(rowRect.X + 10, cy + 4));

            var metaFt = MakeText(entry.Meta, 10, TextMutedBrush, dpi, FontWeights.Normal, rowRect.Width - tagW - 26);
            dc.DrawText(metaFt, new Point(rowRect.X + 10, cy + 20));

            cy += rowH + 6;
        }
    }

    private void DrawKpi(DrawingContext dc, double x, double y, double w, string label, string value, Brush accent, double dpi)
    {
        dc.DrawRoundedRectangle(CardBgBrush, null, new Rect(x, y, w, 46), 8, 8);
        var lFt = MakeText(label, 10, TextMutedBrush, dpi);
        var vFt = MakeText(value, 16, accent, dpi, FontWeights.Bold);
        dc.DrawText(lFt, new Point(x + 10, y + 6));
        dc.DrawText(vFt, new Point(x + 10, y + 21));
    }

    private void DrawRightSlotBoxes(DrawingContext dc, double w, double h, double dpi, double pulse)
    {
        var slots = _latest!.PageSlots;
        if (slots is null || slots.Count == 0) return;

        foreach (var slot in slots)
        {
            double x = Math.Clamp(slot.Region.X, 0, 1) * w;
            double y = Math.Clamp(slot.Region.Y, 0, 1) * h;
            double bw = Math.Clamp(slot.Region.Width, 0, 1) * w;
            double bh = Math.Clamp(slot.Region.Height, 0, 1) * h;
            if (bw < 6 || bh < 6) continue;

            var (stroke, fill, dashed) = slot.State switch
            {
                BackpackSlotVisualState.Scanning => (CyanBrush, CyanFillBrush, false),
                BackpackSlotVisualState.ClickOcr => (CyanBrush, GreenFillBrush, false),
                BackpackSlotVisualState.FastMatched => (GreenBrush, GreenFillBrush, false),
                BackpackSlotVisualState.Pending => (AmberBrush, AmberFillBrush, true),
                _ => (TextMutedBrush, null, true)
            };

            var rect = new Rect(x, y, bw, bh);
            var pen = new Pen(stroke, slot.State == BackpackSlotVisualState.Scanning ? 1.8 : 1.2);
            if (dashed)
                pen.DashStyle = new DashStyle(new double[] { 4, 3 }, _animPhase * 7.0);
            pen.Freeze();
            dc.DrawRectangle(fill, pen, rect);

            // Tech corner brackets
            double cl = Math.Clamp(Math.Min(bw, bh) * 0.24, 5, 16);
            var cornerPen = new Pen(stroke, slot.State == BackpackSlotVisualState.Scanning ? 2.6 + pulse * 0.6 : 2.0)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            cornerPen.Freeze();

            dc.DrawLine(cornerPen, new Point(x, y), new Point(x + cl, y));
            dc.DrawLine(cornerPen, new Point(x, y), new Point(x, y + cl));
            dc.DrawLine(cornerPen, new Point(x + bw, y), new Point(x + bw - cl, y));
            dc.DrawLine(cornerPen, new Point(x + bw, y), new Point(x + bw, y + cl));
            dc.DrawLine(cornerPen, new Point(x, y + bh), new Point(x + cl, y + bh));
            dc.DrawLine(cornerPen, new Point(x, y + bh), new Point(x, y + bh - cl));
            dc.DrawLine(cornerPen, new Point(x + bw, y + bh), new Point(x + bw - cl, y + bh));
            dc.DrawLine(cornerPen, new Point(x + bw, y + bh), new Point(x + bw, y + bh - cl));

            if (slot.State == BackpackSlotVisualState.Scanning)
            {
                double scanY = y + _animPhase * bh;
                var scanPen = new Pen(CyanBrush, 1.8);
                scanPen.Freeze();
                dc.DrawLine(scanPen, new Point(x + 2, scanY), new Point(x + bw - 2, scanY));
            }
        }
    }

    private FormattedText MakeText(string text, double size, Brush brush, double dpi,
        FontWeight? weight = null, double maxWidth = double.PositiveInfinity)
    {
        var tf = weight.HasValue ? new Typeface(_typeface.FontFamily, FontStyles.Normal, weight.Value, FontStretches.Normal) : _typeface;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, size, brush, dpi);
        if (double.IsFinite(maxWidth))
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        return ft;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowDisplayAffinity")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
