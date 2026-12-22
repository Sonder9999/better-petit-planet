using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.GameTask.Backpack;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// Compact animated 4x8 backpack grid visualizer embedded inside BackpackScannerPage.
/// Highlights each slot in real time as icon matching or click-OCR progresses.
/// </summary>
public sealed class BackpackScanMatrixControl : FrameworkElement
{
    private static readonly SolidColorBrush EmptyCellBrush = Freeze(new SolidColorBrush(Color.FromArgb(40, 148, 138, 128)));
    private static readonly SolidColorBrush CellBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(80, 148, 138, 128)));
    private static readonly SolidColorBrush GreenBrush = Freeze(new SolidColorBrush(Color.FromRgb(52, 211, 153)));
    private static readonly SolidColorBrush GreenFill = Freeze(new SolidColorBrush(Color.FromArgb(72, 52, 211, 153)));
    private static readonly SolidColorBrush CyanBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
    private static readonly SolidColorBrush CyanFill = Freeze(new SolidColorBrush(Color.FromArgb(95, 56, 189, 248)));
    private static readonly SolidColorBrush AmberBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 146, 60)));
    private static readonly SolidColorBrush AmberFill = Freeze(new SolidColorBrush(Color.FromArgb(72, 251, 146, 60)));
    private static readonly SolidColorBrush ScanBeamBrush = Freeze(new SolidColorBrush(Color.FromArgb(140, 56, 189, 248)));

    private readonly DispatcherTimer _animTimer;
    private double _animPhase;

    public static readonly DependencyProperty PageSlotsProperty =
        DependencyProperty.Register(nameof(PageSlots), typeof(IReadOnlyList<BackpackSlotVisual>), typeof(BackpackScanMatrixControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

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
        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible || !IsScanning)
            {
                _animTimer.Stop();
                return;
            }
            _animPhase = (_animPhase + 0.045) % 1.0;
            InvalidateVisual();
        };

        IsVisibleChanged += (_, _) => SyncTimer();
        Unloaded += (_, _) => _animTimer.Stop();
    }

    private static void OnIsScanningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BackpackScanMatrixControl ctrl) ctrl.SyncTimer();
    }

    private void SyncTimer()
    {
        if (IsVisible && IsScanning)
        {
            if (!_animTimer.IsEnabled) _animTimer.Start();
        }
        else if (_animTimer.IsEnabled)
        {
            _animTimer.Stop();
        }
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
        double cellW = (w - gap * (cols - 1)) / cols;
        double cellH = (h - gap * (rows - 1)) / rows;
        double cellSize = Math.Max(8, Math.Min(cellW, cellH));
        double totalW = cellSize * cols + gap * (cols - 1);
        double totalH = cellSize * rows + gap * (rows - 1);
        double ox = (w - totalW) * 0.5;
        double oy = (h - totalH) * 0.5;

        var lookup = new Dictionary<(int Row, int Col), BackpackSlotVisual>();
        if (PageSlots is not null)
        {
            foreach (var s in PageSlots)
                lookup[(s.VisibleRow, s.Col)] = s;
        }

        var defaultPen = new Pen(CellBorderBrush, 1.0);
        defaultPen.Freeze();
        double pulse = 0.5 + 0.5 * Math.Sin(_animPhase * Math.PI * 2.0);

        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            double x = ox + c * (cellSize + gap);
            double y = oy + r * (cellSize + gap);
            var rect = new Rect(x, y, cellSize, cellSize);

            if (lookup.TryGetValue((r, c), out var visual))
            {
                var (stroke, fill) = visual.State switch
                {
                    BackpackSlotVisualState.Scanning => (CyanBrush, CyanFill),
                    BackpackSlotVisualState.ClickOcr => (CyanBrush, GreenFill),
                    BackpackSlotVisualState.FastMatched => (GreenBrush, GreenFill),
                    BackpackSlotVisualState.Pending => (AmberBrush, AmberFill),
                    _ => (CellBorderBrush, EmptyCellBrush)
                };
                var pen = new Pen(stroke, visual.State == BackpackSlotVisualState.Scanning ? 1.8 + pulse * 0.6 : 1.2);
                pen.Freeze();
                dc.DrawRoundedRectangle(fill, pen, rect, 5, 5);
            }
            else
            {
                dc.DrawRoundedRectangle(EmptyCellBrush, defaultPen, rect, 5, 5);
            }
        }

        if (IsScanning)
        {
            double beamY = oy + _animPhase * totalH;
            var beamPen = new Pen(ScanBeamBrush, 2.0);
            beamPen.Freeze();
            dc.DrawLine(beamPen, new Point(ox, beamY), new Point(ox + totalW, beamY));
        }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
