using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using BetterPetitPlanet.Automation.Modules.Backpack;

namespace BetterPetitPlanet.App.Controls;

/// <summary>
/// 60fps animated 4x8 backpack grid visualizer embedded inside BackpackScannerPage.
/// Features cubic-eased slot lock-on bloom flashes and a soft gradient scan wave while active.
/// </summary>
public sealed class BackpackScanMatrixControl : FrameworkElement
{
    private static readonly SolidColorBrush EmptyFill = Freeze(new SolidColorBrush(Color.FromArgb(36, 148, 138, 128)));
    private static readonly SolidColorBrush BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(78, 148, 138, 128)));
    private static readonly SolidColorBrush GreenStroke = Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153)));
    private static readonly SolidColorBrush GreenFill = Freeze(new SolidColorBrush(Color.FromArgb(80, 52, 211, 153)));
    private static readonly SolidColorBrush CyanStroke = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
    private static readonly SolidColorBrush CyanFill = Freeze(new SolidColorBrush(Color.FromArgb(95, 56, 189, 248)));
    private static readonly SolidColorBrush AmberStroke = Freeze(new SolidColorBrush(Color.FromRgb(251, 146, 60)));
    private static readonly SolidColorBrush AmberFill = Freeze(new SolidColorBrush(Color.FromArgb(75, 251, 146, 60)));

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<(int Row, int Col), (BackpackSlotVisualState State, double ChangedAt)> _flash = [];
    private bool _subscribed;

    public static readonly DependencyProperty PageSlotsProperty =
        DependencyProperty.Register(nameof(PageSlots), typeof(IReadOnlyList<BackpackSlotVisual>), typeof(BackpackScanMatrixControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSlotsChanged));

    public static readonly DependencyProperty IsScanningProperty =
        DependencyProperty.Register(nameof(IsScanning), typeof(bool), typeof(BackpackScanMatrixControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnIsScanningChanged));

    public IReadOnlyList<BackpackSlotVisual>? PageSlots
    {
        get => (IReadOnlyList<BackpackSlotVisual>?)GetValue(PageSlotsProperty);
        set => SetValue(PageSlotsProperty, value);
    }

    public bool IsScanning
    {
        get => (bool)GetValue(IsScanningProperty);
        set => SetValue(IsScanningProperty, value);
    }

    public BackpackScanMatrixControl()
    {
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => SyncAnimation();
        Unloaded += (_, _) => StopAnimation();
    }

    private static void OnSlotsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not BackpackScanMatrixControl ctrl) return;
        double now = ctrl._clock.Elapsed.TotalSeconds;
        if (e.NewValue is IReadOnlyList<BackpackSlotVisual> slots)
        {
            foreach (var s in slots)
            {
                var key = (s.VisibleRow, s.Col);
                if (!ctrl._flash.TryGetValue(key, out var prev) || prev.State != s.State)
                    ctrl._flash[key] = (s.State, now);
            }
        }
        else
        {
            ctrl._flash.Clear();
        }
        ctrl.SyncAnimation();
    }

    private static void OnIsScanningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BackpackScanMatrixControl ctrl) ctrl.SyncAnimation();
    }

    private bool HasActiveFlash(double now) => _flash.Values.Any(v => now - v.ChangedAt < 0.38);

    private void SyncAnimation()
    {
        if (IsVisible && (IsScanning || HasActiveFlash(_clock.Elapsed.TotalSeconds)))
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
        double now = _clock.Elapsed.TotalSeconds;
        if (!IsVisible || (!IsScanning && !HasActiveFlash(now)))
        {
            StopAnimation();
            InvalidateVisual();
            return;
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        const int cols = 4;
        const int rows = 8;
        const double gap = 5;
        double cellSize = Math.Max(8, Math.Min((w - gap * (cols - 1)) / cols, (h - gap * (rows - 1)) / rows));
        double totalW = cellSize * cols + gap * (cols - 1);
        double totalH = cellSize * rows + gap * (rows - 1);
        double ox = (w - totalW) * 0.5;
        double oy = (h - totalH) * 0.5;

        var lookup = new Dictionary<(int Row, int Col), BackpackSlotVisual>();
        if (PageSlots is not null)
            foreach (var s in PageSlots) lookup[(s.VisibleRow, s.Col)] = s;

        double now = _clock.Elapsed.TotalSeconds;
        double pulse = 0.5 + 0.5 * Math.Sin(now * 5.0);
        var defaultPen = new Pen(BorderBrush, 1.0);
        defaultPen.Freeze();

        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            var rect = new Rect(ox + c * (cellSize + gap), oy + r * (cellSize + gap), cellSize, cellSize);
            if (lookup.TryGetValue((r, c), out var visual))
            {
                var (stroke, fill) = visual.State switch
                {
                    BackpackSlotVisualState.Scanning => (CyanStroke, CyanFill),
                    BackpackSlotVisualState.ClickOcr => (CyanStroke, GreenFill),
                    BackpackSlotVisualState.FastMatched => (GreenStroke, GreenFill),
                    BackpackSlotVisualState.Pending => (AmberStroke, AmberFill),
                    _ => (BorderBrush, EmptyFill)
                };
                var pen = new Pen(stroke, visual.State == BackpackSlotVisualState.Scanning ? 1.6 + pulse * 0.6 : 1.2);
                pen.Freeze();
                dc.DrawRoundedRectangle(fill, pen, rect, 5, 5);

                if (_flash.TryGetValue((r, c), out var flash) && visual.State != BackpackSlotVisualState.Empty)
                {
                    double t = (now - flash.ChangedAt) / 0.35;
                    if (t is >= 0 and < 1)
                    {
                        double ease = 1.0 - Math.Pow(1.0 - t, 3);
                        double expand = 1.0 + ease * 4.5;
                        byte alpha = (byte)(185 * (1.0 - ease));
                        var color = stroke.Color;
                        var glowPen = new Pen(Freeze(new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B))), 1.8);
                        glowPen.Freeze();
                        var bloom = new Rect(rect.X - expand, rect.Y - expand, rect.Width + expand * 2, rect.Height + expand * 2);
                        dc.DrawRoundedRectangle(null, glowPen, bloom, 6, 6);
                    }
                }
            }
            else
            {
                dc.DrawRoundedRectangle(EmptyFill, defaultPen, rect, 5, 5);
            }
        }

        if (IsScanning)
        {
            double cycle = (now / 2.0) % 1.0;
            double eased = 0.5 - 0.5 * Math.Cos(cycle * Math.PI * 2.0);
            double beamY = oy + eased * totalH;
            const double bandH = 26;
            var grad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(0, 56, 189, 248), 0));
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(95, 56, 189, 248), 0.5));
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(0, 56, 189, 248), 1));
            grad.Freeze();
            dc.DrawRectangle(grad, null, new Rect(ox, Math.Max(oy, beamY - bandH * 0.5), totalW, bandH));
        }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
