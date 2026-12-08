using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.ViewModel.Windows;

namespace BetterPetitPlanet.View.Controls;

public sealed class PianoRollControl : FrameworkElement
{
    private static readonly MusicLane[] VisualLanes =
    [
        MusicLane.L, // Row 0: B4
        MusicLane.K, // Row 1: A4
        MusicLane.J, // Row 2: G4
        MusicLane.F, // Row 3: F4
        MusicLane.D, // Row 4: E4
        MusicLane.S, // Row 5: D4
        MusicLane.A, // Row 6: C4
    ];

    private static readonly string[] NoteNames = ["B4", "A4", "G4", "F4", "E4", "D4", "C4"];

    private const double HeaderWidth = 78.0;
    private const double RulerHeight = 28.0;
    private const double ResizeHandleWidth = 8.0;

    public static readonly DependencyProperty EventsProperty =
        DependencyProperty.Register(nameof(Events), typeof(ObservableCollection<PerformanceEvent>), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnEventsChanged));

    public ObservableCollection<PerformanceEvent>? Events
    {
        get => (ObservableCollection<PerformanceEvent>?)GetValue(EventsProperty);
        set => SetValue(EventsProperty, value);
    }

    public static readonly DependencyProperty BpmProperty =
        DependencyProperty.Register(nameof(Bpm), typeof(double), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(120.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Bpm
    {
        get => (double)GetValue(BpmProperty);
        set => SetValue(BpmProperty, value);
    }

    public static readonly DependencyProperty TimeSignatureProperty =
        DependencyProperty.Register(nameof(TimeSignature), typeof(string), typeof(PianoRollControl),
            new FrameworkPropertyMetadata("4/4", FrameworkPropertyMetadataOptions.AffectsRender));

    public string TimeSignature
    {
        get => (string)GetValue(TimeSignatureProperty);
        set => SetValue(TimeSignatureProperty, value);
    }

    public static readonly DependencyProperty PlayheadMsProperty =
        DependencyProperty.Register(nameof(PlayheadMs), typeof(double), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender, OnPlayheadChanged));

    public double PlayheadMs
    {
        get => (double)GetValue(PlayheadMsProperty);
        set => SetValue(PlayheadMsProperty, value);
    }

    public static readonly DependencyProperty PixelsPerSecondProperty =
        DependencyProperty.Register(nameof(PixelsPerSecond), typeof(double), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(160.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double PixelsPerSecond
    {
        get => (double)GetValue(PixelsPerSecondProperty);
        set => SetValue(PixelsPerSecondProperty, value);
    }

    public static readonly DependencyProperty GridDivisionProperty =
        DependencyProperty.Register(nameof(GridDivision), typeof(int), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(4, FrameworkPropertyMetadataOptions.AffectsRender));

    public int GridDivision
    {
        get => (int)GetValue(GridDivisionProperty);
        set => SetValue(GridDivisionProperty, value);
    }

    public static readonly DependencyProperty SnapEnabledProperty =
        DependencyProperty.Register(nameof(SnapEnabled), typeof(bool), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(true));

    public bool SnapEnabled
    {
        get => (bool)GetValue(SnapEnabledProperty);
        set => SetValue(SnapEnabledProperty, value);
    }

    public static readonly DependencyProperty HorizontalScrollOffsetProperty =
        DependencyProperty.Register(nameof(HorizontalScrollOffset), typeof(double), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double HorizontalScrollOffset
    {
        get => (double)GetValue(HorizontalScrollOffsetProperty);
        set => SetValue(HorizontalScrollOffsetProperty, value);
    }

    public static readonly DependencyProperty SelectedEventProperty =
        DependencyProperty.Register(nameof(SelectedEvent), typeof(PerformanceEvent), typeof(PianoRollControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    public PerformanceEvent? SelectedEvent
    {
        get => (PerformanceEvent?)GetValue(SelectedEventProperty);
        set => SetValue(SelectedEventProperty, value);
    }

    public event Action<MusicLane, int>? LaneAuditionRequested;
    public event Action<double>? SeekRequested;
    public event Action? SelectionChanged;

    private enum DragMode { None, MoveNotes, ResizeNote, MarqueeSelect, ScrubRuler }

    private DragMode _dragMode = DragMode.None;
    private Point _dragStartPoint;
    private Point _currentMousePoint;
    private PerformanceEvent? _primaryDragEvent;
    private int _lastAuditionRow = -1;
    private int _hoveredKeyRow = -1;

    private readonly Dictionary<PerformanceEvent, (int TimeMs, int Row, int DurationMs)> _dragSnapshot = [];
    private readonly HashSet<PerformanceEvent> _marqueeSelection = [];

    private static readonly Brush BgDarkBrush = CreateFrozenBrush(24, 26, 31);
    private static readonly Brush LaneEvenBrush = CreateFrozenBrush(30, 33, 40);
    private static readonly Brush LaneOddBrush = CreateFrozenBrush(26, 29, 35);
    private static readonly Brush RulerBgBrush = CreateFrozenBrush(20, 22, 26);
    private static readonly Brush KeyBgBrush = CreateFrozenBrush(242, 244, 248);
    private static readonly Brush KeyHoverBrush = CreateFrozenBrush(214, 228, 255);
    private static readonly Brush NoteFillBrush = CreateFrozenBrush(56, 152, 236);
    private static readonly Brush NoteSelectedBrush = CreateFrozenBrush(255, 178, 56);
    private static readonly Brush PlayheadBrush = CreateFrozenBrush(244, 67, 54);
    private static readonly Brush MarqueeFillBrush = CreateFrozenAlphaBrush(45, 56, 152, 236);

    private static readonly Pen BarLinePen = CreateFrozenPen(Color.FromArgb(95, 255, 255, 255), 1.2);
    private static readonly Pen BeatLinePen = CreateFrozenPen(Color.FromArgb(45, 255, 255, 255), 1.0);
    private static readonly Pen SubGridPen = CreateFrozenPen(Color.FromArgb(20, 255, 255, 255), 1.0);
    private static readonly Pen LaneBorderPen = CreateFrozenPen(Color.FromArgb(35, 255, 255, 255), 1.0);
    private static readonly Pen NoteBorderPen = CreateFrozenPen(Color.FromArgb(220, 255, 255, 255), 1.2);
    private static readonly Pen PlayheadPen = CreateFrozenPen(Color.FromRgb(244, 67, 54), 1.8);
    private static readonly Pen MarqueePen = CreateFrozenPen(Color.FromRgb(56, 152, 236), 1.0);

    static PianoRollControl()
    {
        FocusableProperty.OverrideMetadata(typeof(PianoRollControl), new FrameworkPropertyMetadata(true));
    }

    public PianoRollControl()
    {
        ClipToBounds = true;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var bsh = new SolidColorBrush(Color.FromRgb(r, g, b));
        bsh.Freeze();
        return bsh;
    }

    private static SolidColorBrush CreateFrozenAlphaBrush(byte a, byte r, byte g, byte b)
    {
        var bsh = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        bsh.Freeze();
        return bsh;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    private static void OnEventsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (PianoRollControl)d;
        if (e.OldValue is ObservableCollection<PerformanceEvent> oldCol)
            oldCol.CollectionChanged -= ctrl.OnEventsCollectionChanged;
        if (e.NewValue is ObservableCollection<PerformanceEvent> newCol)
            newCol.CollectionChanged += ctrl.OnEventsCollectionChanged;
        ctrl.InvalidateVisual();
    }

    private void OnEventsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    private static void OnPlayheadChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (PianoRollControl)d;
        double playX = ctrl.MsToX((double)e.NewValue);
        double viewWidth = Math.Max(100, ctrl.ActualWidth - HeaderWidth);
        if (playX > ctrl.HorizontalScrollOffset + viewWidth - 40)
            ctrl.HorizontalScrollOffset = Math.Max(0, playX - viewWidth * 0.25);
        else if (playX < ctrl.HorizontalScrollOffset)
            ctrl.HorizontalScrollOffset = Math.Max(0, playX - 40);
        ctrl.InvalidateVisual();
    }

    private static int LaneToRow(MusicLane lane) => lane switch
    {
        MusicLane.L => 0,
        MusicLane.K => 1,
        MusicLane.J => 2,
        MusicLane.F => 3,
        MusicLane.D => 4,
        MusicLane.S => 5,
        _ => 6
    };

    private static MusicLane GetEventLane(PerformanceEvent ev)
        => MidiEditorViewModel.NormalizeLane(ev.Key);

    private double RowHeight => Math.Max(28.0, (ActualHeight - RulerHeight) / VisualLanes.Length);
    private double MsToX(double ms) => (ms / 1000.0) * PixelsPerSecond;
    private double XToMs(double x) => Math.Max(0.0, (x / PixelsPerSecond) * 1000.0);

    private double GetBeatMs() => 60000.0 / Math.Clamp(Bpm, 30.0, 400.0);
    private int GetBeatsPerBar() => MidiEditorViewModel.ParseBeatsPerBar(TimeSignature);

    private int SnapMs(double rawMs)
    {
        if (!SnapEnabled) return Math.Max(0, (int)Math.Round(rawMs));
        double stepMs = GetBeatMs() / Math.Max(1, GridDivision);
        return Math.Max(0, (int)Math.Round(Math.Round(rawMs / stepMs) * stepMs));
    }

    private int SnapDurationMs(double rawDurationMs)
    {
        double stepMs = GetBeatMs() / Math.Max(1, GridDivision);
        if (!SnapEnabled) return Math.Max(45, (int)Math.Round(rawDurationMs));
        return Math.Max(45, (int)Math.Round(Math.Round(rawDurationMs / stepMs) * stepMs));
    }

    private MidiEditorViewModel? Vm => DataContext as MidiEditorViewModel;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= HeaderWidth || h <= RulerHeight) return;

        double rowH = RowHeight;
        double gridWidth = w - HeaderWidth;

        dc.DrawRectangle(BgDarkBrush, null, new Rect(0, 0, w, h));
        for (int r = 0; r < VisualLanes.Length; r++)
        {
            double y = RulerHeight + r * rowH;
            dc.DrawRectangle(r % 2 == 0 ? LaneEvenBrush : LaneOddBrush, null, new Rect(HeaderWidth, y, gridWidth, rowH));
            dc.DrawLine(LaneBorderPen, new Point(HeaderWidth, y + rowH), new Point(w, y + rowH));
        }

        double beatMs = GetBeatMs();
        int beatsPerBar = GetBeatsPerBar();
        int div = Math.Max(1, GridDivision);
        double subStepMs = beatMs / div;

        double startMs = XToMs(HorizontalScrollOffset);
        double endMs = XToMs(HorizontalScrollOffset + gridWidth);
        long firstStep = (long)Math.Floor(startMs / subStepMs);
        long lastStep = (long)Math.Ceiling(endMs / subStepMs);

        dc.PushClip(new RectangleGeometry(new Rect(HeaderWidth, 0, gridWidth, h)));
        dc.DrawRectangle(RulerBgBrush, null, new Rect(HeaderWidth, 0, gridWidth, RulerHeight));

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (long step = firstStep; step <= lastStep; step++)
        {
            double ms = step * subStepMs;
            double screenX = HeaderWidth + MsToX(ms) - HorizontalScrollOffset;

            bool isBar = step % (beatsPerBar * div) == 0;
            bool isBeat = step % div == 0;

            Pen pen = isBar ? BarLinePen : (isBeat ? BeatLinePen : SubGridPen);
            dc.DrawLine(pen, new Point(screenX, RulerHeight), new Point(screenX, h));

            if (isBar)
            {
                long barNum = step / (beatsPerBar * div) + 1;
                var ft = new FormattedText(
                    $"{barNum}",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),
                    11,
                    Brushes.LightGray,
                    dpi);
                dc.DrawText(ft, new Point(screenX + 4, 6));
                dc.DrawLine(BarLinePen, new Point(screenX, 0), new Point(screenX, RulerHeight));
            }
            else if (isBeat)
            {
                dc.DrawLine(BeatLinePen, new Point(screenX, RulerHeight * 0.55), new Point(screenX, RulerHeight));
            }
        }

        if (Events != null)
        {
            var vm = Vm;
            foreach (var ev in Events)
            {
                double x1 = HeaderWidth + MsToX(ev.TimeMs) - HorizontalScrollOffset;
                double noteW = Math.Max(8.0, MsToX(ev.DurationMs));
                if (x1 + noteW < HeaderWidth || x1 > w) continue;

                int row = LaneToRow(GetEventLane(ev));
                double y = RulerHeight + row * rowH + 3;
                double noteH = Math.Max(10.0, rowH - 6);

                bool isSelected = vm?.IsEventSelected(ev) == true || _marqueeSelection.Contains(ev) || ReferenceEquals(SelectedEvent, ev);
                var rect = new Rect(x1, y, noteW, noteH);
                dc.DrawRoundedRectangle(
                    isSelected ? NoteSelectedBrush : NoteFillBrush,
                    isSelected ? NoteBorderPen : null,
                    rect, 4, 4);

                if (noteW > 26)
                {
                    var label = new FormattedText(
                        $"{NoteNames[row]} ({VisualLanes[row]})",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        new Typeface("Segoe UI"),
                        10.5,
                        isSelected ? Brushes.Black : Brushes.White,
                        dpi);
                    dc.DrawText(label, new Point(x1 + 5, y + (noteH - label.Height) * 0.5));
                }
            }
        }

        if (_dragMode == DragMode.MarqueeSelect)
        {
            dc.DrawRectangle(MarqueeFillBrush, MarqueePen, new Rect(_dragStartPoint, _currentMousePoint));
        }

        double playheadScreenX = HeaderWidth + MsToX(PlayheadMs) - HorizontalScrollOffset;
        if (playheadScreenX >= HeaderWidth && playheadScreenX <= w)
        {
            dc.DrawLine(PlayheadPen, new Point(playheadScreenX, 0), new Point(playheadScreenX, h));
            var headTri = new StreamGeometry();
            using (var ctx = headTri.Open())
            {
                ctx.BeginFigure(new Point(playheadScreenX - 6, 0), true, true);
                ctx.LineTo(new Point(playheadScreenX + 6, 0), true, false);
                ctx.LineTo(new Point(playheadScreenX, 10), true, false);
            }
            headTri.Freeze();
            dc.DrawGeometry(PlayheadBrush, null, headTri);
        }

        dc.Pop();

        dc.DrawRectangle(RulerBgBrush, null, new Rect(0, 0, HeaderWidth, RulerHeight));
        for (int r = 0; r < VisualLanes.Length; r++)
        {
            double y = RulerHeight + r * rowH;
            dc.DrawRoundedRectangle(r == _hoveredKeyRow ? KeyHoverBrush : KeyBgBrush, null, new Rect(1, y + 1, HeaderWidth - 3, rowH - 2), 4, 4);

            var pitchText = new FormattedText(
                $"{NoteNames[r]} [{VisualLanes[r]}]",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                12,
                Brushes.Black,
                dpi);
            dc.DrawText(pitchText, new Point(10, y + (rowH - pitchText.Height) * 0.5));
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double factor = e.Delta > 0 ? 1.15 : 0.87;
            PixelsPerSecond = Math.Clamp(PixelsPerSecond * factor, 40.0, 800.0);
        }
        else
        {
            HorizontalScrollOffset = Math.Max(0.0, HorizontalScrollOffset - e.Delta * 0.6);
        }
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        Focus();
        Point pos = e.GetPosition(this);

        if (pos.X < HeaderWidth && pos.Y >= RulerHeight)
        {
            int row = Math.Clamp((int)((pos.Y - RulerHeight) / RowHeight), 0, VisualLanes.Length - 1);
            LaneAuditionRequested?.Invoke(VisualLanes[row], 260);
            e.Handled = true;
            return;
        }

        if (pos.X >= HeaderWidth && pos.Y < RulerHeight)
        {
            _dragMode = DragMode.ScrubRuler;
            CaptureMouse();
            double ms = XToMs(pos.X - HeaderWidth + HorizontalScrollOffset);
            SeekRequested?.Invoke(SnapEnabled ? SnapMs(ms) : ms);
            e.Handled = true;
            return;
        }

        if (Events == null) return;

        var hit = HitTestEvent(pos, out bool onRightEdge);

        if (e.ChangedButton == MouseButton.Right && hit != null)
        {
            Events.Remove(hit);
            Vm?.SetEventSelection(hit, false);
            if (ReferenceEquals(SelectedEvent, hit))
                SelectedEvent = Events.FirstOrDefault();
            SelectionChanged?.Invoke();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        if (e.ClickCount == 2 && hit == null)
        {
            int row = Math.Clamp((int)((pos.Y - RulerHeight) / RowHeight), 0, VisualLanes.Length - 1);
            int timeMs = SnapMs(XToMs(pos.X - HeaderWidth + HorizontalScrollOffset));
            int durMs = Math.Max(100, (int)Math.Round(GetBeatMs() / Math.Max(1, GridDivision)));
            var lane = VisualLanes[row];

            var created = new PerformanceEvent
            {
                NoteId = Guid.NewGuid().ToString("N")[..8],
                TimeMs = timeMs,
                Key = lane.ToString(),
                DurationMs = durMs,
                Kind = durMs > 200 ? MusicNoteKind.Hold : MusicNoteKind.Tap
            };

            Events.Add(created);
            Vm?.ReplaceSelection([created]);
            SelectedEvent = created;
            SelectionChanged?.Invoke();
            LaneAuditionRequested?.Invoke(lane, durMs);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        _dragStartPoint = pos;
        _currentMousePoint = pos;

        if (hit != null)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (ctrl)
            {
                bool nextSel = !(Vm?.IsEventSelected(hit) ?? false);
                Vm?.SetEventSelection(hit, nextSel);
            }
            else if (Vm?.IsEventSelected(hit) != true)
            {
                Vm?.ReplaceSelection([hit]);
            }

            SelectedEvent = hit;
            SelectionChanged?.Invoke();

            _primaryDragEvent = hit;
            _lastAuditionRow = LaneToRow(GetEventLane(hit));
            LaneAuditionRequested?.Invoke(GetEventLane(hit), Math.Min(hit.DurationMs, 260));

            _dragSnapshot.Clear();
            foreach (var ev in Events.Where(x => Vm?.IsEventSelected(x) == true || ReferenceEquals(x, hit)))
            {
                _dragSnapshot[ev] = (ev.TimeMs, LaneToRow(GetEventLane(ev)), ev.DurationMs);
            }

            _dragMode = onRightEdge ? DragMode.ResizeNote : DragMode.MoveNotes;
            CaptureMouse();
        }
        else
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            {
                Vm?.ClearEventSelection();
                SelectedEvent = null;
                SelectionChanged?.Invoke();
            }
            _marqueeSelection.Clear();
            _dragMode = DragMode.MarqueeSelect;
            CaptureMouse();
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point pos = e.GetPosition(this);
        _currentMousePoint = pos;

        if (_dragMode == DragMode.None)
        {
            int newHover = (pos.X < HeaderWidth && pos.Y >= RulerHeight)
                ? Math.Clamp((int)((pos.Y - RulerHeight) / RowHeight), 0, VisualLanes.Length - 1)
                : -1;
            if (newHover != _hoveredKeyRow)
            {
                _hoveredKeyRow = newHover;
                InvalidateVisual();
            }

            if (pos.X >= HeaderWidth && pos.Y >= RulerHeight)
            {
                var hit = HitTestEvent(pos, out bool onRightEdge);
                Cursor = hit == null ? Cursors.Arrow : (onRightEdge ? Cursors.SizeWE : Cursors.SizeAll);
            }
            else
            {
                Cursor = Cursors.Hand;
            }
            return;
        }

        if (_dragMode == DragMode.ScrubRuler)
        {
            double ms = XToMs(pos.X - HeaderWidth + HorizontalScrollOffset);
            SeekRequested?.Invoke(SnapEnabled ? SnapMs(ms) : ms);
            return;
        }

        if (_dragMode == DragMode.MoveNotes && _primaryDragEvent != null && _dragSnapshot.TryGetValue(_primaryDragEvent, out var baseState))
        {
            double deltaMs = ((pos.X - _dragStartPoint.X) / PixelsPerSecond) * 1000.0;
            int snappedPrimaryTime = SnapMs(baseState.TimeMs + deltaMs);
            int actualDeltaMs = snappedPrimaryTime - baseState.TimeMs;

            int deltaRow = (int)Math.Round((pos.Y - _dragStartPoint.Y) / RowHeight);
            int targetPrimaryRow = Math.Clamp(baseState.Row + deltaRow, 0, VisualLanes.Length - 1);
            int actualDeltaRow = targetPrimaryRow - baseState.Row;

            foreach (var (ev, orig) in _dragSnapshot)
            {
                ev.TimeMs = Math.Max(0, orig.TimeMs + actualDeltaMs);
                int r = Math.Clamp(orig.Row + actualDeltaRow, 0, VisualLanes.Length - 1);
                ev.Key = VisualLanes[r].ToString();
            }

            if (targetPrimaryRow != _lastAuditionRow)
            {
                _lastAuditionRow = targetPrimaryRow;
                LaneAuditionRequested?.Invoke(VisualLanes[targetPrimaryRow], 200);
            }
            InvalidateVisual();
        }
        else if (_dragMode == DragMode.ResizeNote)
        {
            double deltaMs = ((pos.X - _dragStartPoint.X) / PixelsPerSecond) * 1000.0;
            foreach (var (ev, orig) in _dragSnapshot)
            {
                int nextDur = SnapDurationMs(orig.DurationMs + deltaMs);
                ev.DurationMs = nextDur;
                ev.Kind = nextDur > 200 ? MusicNoteKind.Hold : MusicNoteKind.Tap;
            }
            InvalidateVisual();
        }
        else if (_dragMode == DragMode.MarqueeSelect && Events != null)
        {
            var marquee = new Rect(_dragStartPoint, pos);
            double rowH = RowHeight;
            _marqueeSelection.Clear();
            foreach (var ev in Events)
            {
                double x1 = HeaderWidth + MsToX(ev.TimeMs) - HorizontalScrollOffset;
                double noteW = Math.Max(8.0, MsToX(ev.DurationMs));
                double y = RulerHeight + LaneToRow(GetEventLane(ev)) * rowH + 3;
                var noteRect = new Rect(x1, y, noteW, Math.Max(10.0, rowH - 6));
                if (marquee.IntersectsWith(noteRect))
                    _marqueeSelection.Add(ev);
            }
            InvalidateVisual();
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None) return;

        if (_dragMode == DragMode.MarqueeSelect)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                foreach (var ev in _marqueeSelection) Vm?.SetEventSelection(ev, true);
            }
            else
            {
                Vm?.ReplaceSelection(_marqueeSelection);
            }
            SelectedEvent = Vm?.GetSelectedEventsOrdered().FirstOrDefault();
            SelectionChanged?.Invoke();
        }

        _marqueeSelection.Clear();
        _dragMode = DragMode.None;
        _dragSnapshot.Clear();
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    private PerformanceEvent? HitTestEvent(Point pos, out bool onRightEdge)
    {
        onRightEdge = false;
        if (Events == null || pos.X < HeaderWidth || pos.Y < RulerHeight) return null;

        double rowH = RowHeight;
        for (int i = Events.Count - 1; i >= 0; i--)
        {
            var ev = Events[i];
            double x1 = HeaderWidth + MsToX(ev.TimeMs) - HorizontalScrollOffset;
            double noteW = Math.Max(8.0, MsToX(ev.DurationMs));
            double y1 = RulerHeight + LaneToRow(GetEventLane(ev)) * rowH + 3;
            double y2 = y1 + Math.Max(10.0, rowH - 6);

            if (pos.X >= x1 && pos.X <= x1 + noteW && pos.Y >= y1 && pos.Y <= y2)
            {
                onRightEdge = noteW >= 14 && (x1 + noteW - pos.X) <= ResizeHandleWidth;
                return ev;
            }
        }
        return null;
    }
}