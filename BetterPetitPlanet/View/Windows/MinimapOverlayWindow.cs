using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.GameTask.Navigation;

namespace BetterPetitPlanet.View.Windows;

/// <summary>
/// Native WPF High-DPI minimap window supporting:
/// - Overlay HUD mode (borderless, topmost, click-through when locked) vs Windowed mode (title bar, taskbar, interactive)
/// - Dynamic WDA_EXCLUDEFROMCAPTURE <-> WDA_NONE capture affinity toggle
/// - Local-follow zoom <-> Full-island overview rendering
/// - Edit mode: drag-to-move, mouse-wheel zoom, click POI to toggle exclude, right-drag box-select to batch exclude
/// - One-click PNG screenshot export
/// </summary>
public sealed class MinimapOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaNone = 0x00000000;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private MinimapRenderSnapshot _snapshot = new(
        0, null, 0, 0, null, Array.Empty<NavWaypoint>(), Array.Empty<IslandPoi>(), 0, 0, false, false, "寰呮満");

    private BitmapSource? _mapBitmap;
    private string? _cachedImagePath;
    private long _cachedImageRevision = -1;

    private bool _isWindowedMode;
    private bool _isEditMode;
    private bool _allowScreenCapture;

    private bool _isBoxSelecting;
    private Point _boxStartScreen;
    private Point _boxCurrentScreen;

    // Last transform parameters (map pixels <-> window DIPs)
    private double _lastScale = 1.0;
    private double _lastViewOriginX;
    private double _lastViewOriginY;
    private double _lastOffsetX;
    private double _lastOffsetY;

    public event Action<string>? PoiClicked;
    public event Action<double, double, double, double>? BoxSelectCompleted;
    public event Action<double, double>? WindowMoved;
    public event Action<int>? SizeAdjusted;

    public MinimapOverlayWindow(bool windowedMode)
    {
        _isWindowedMode = windowedMode;
        Title = "BetterPetitPlanet 小地图";
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        if (windowedMode)
        {
            WindowStyle = WindowStyle.ToolWindow;
            AllowsTransparency = false;
            Background = new SolidColorBrush(Color.FromRgb(22, 24, 30));
            Topmost = false;
            ShowInTaskbar = true;
            ShowActivated = true;
            ResizeMode = ResizeMode.CanResize;
            Width = 420;
            Height = 420;
        }
        else
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            Width = 240;
            Height = 240;
        }

        MouseLeftButtonDown += OnMouseLeftDown;
        MouseRightButtonDown += OnMouseRightDown;
        MouseMove += OnMouseMoveCanvas;
        MouseRightButtonUp += OnMouseRightUp;
        MouseWheel += OnMouseWheelCanvas;
        LocationChanged += (_, _) =>
        {
            if (IsLoaded && !double.IsNaN(Left) && !double.IsNaN(Top))
                WindowMoved?.Invoke(Left, Top);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyNativeWindowFlags();
    }

    public void ConfigurePresentation(int sizePx, int opacityPercent, bool editMode, bool allowScreenCapture)
    {
        _isEditMode = editMode;
        _allowScreenCapture = allowScreenCapture;

        if (!_isWindowedMode)
        {
            int clampedSize = Math.Clamp(sizePx, 140, 720);
            if (Math.Abs(Width - clampedSize) > 0.5 || Math.Abs(Height - clampedSize) > 0.5)
            {
                Width = clampedSize;
                Height = clampedSize;
            }
        }

        Opacity = Math.Clamp(opacityPercent, 25, 100) / 100.0;
        IsHitTestVisible = _isWindowedMode || _isEditMode;
        ApplyNativeWindowFlags();
        InvalidateVisual();
    }

    public void UpdateSnapshot(MinimapRenderSnapshot snapshot)
    {
        _snapshot = snapshot;
        EnsureMapBitmapLoaded(snapshot);
        InvalidateVisual();
    }

    public bool SavePng(string outputPath)
    {
        try
        {
            int pxW = Math.Max(1, (int)Math.Ceiling(ActualWidth));
            int pxH = Math.Max(1, (int)Math.Ceiling(ActualHeight));
            var dpi = VisualTreeHelper.GetDpi(this);
            var rtb = new RenderTargetBitmap(
                (int)Math.Ceiling(pxW * dpi.DpiScaleX),
                (int)Math.Ceiling(pxH * dpi.DpiScaleY),
                dpi.PixelsPerInchX,
                dpi.PixelsPerInchY,
                PixelFormats.Pbgra32);
            rtb.Render(this);

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            string tmpPath = outputPath + ".tmp";
            using (var fs = File.Create(tmpPath))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                encoder.Save(fs);
            }
            File.Move(tmpPath, outputPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyNativeWindowFlags()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (!_isWindowedMode)
        {
            long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
            exStyle |= WsExToolWindow | WsExNoActivate;
            if (_isEditMode)
                exStyle &= ~WsExTransparent;
            else
                exStyle |= WsExTransparent;
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle));
        }

        SetWindowDisplayAffinity(hwnd, _allowScreenCapture ? WdaNone : WdaExcludeFromCapture);
    }

    private void EnsureMapBitmapLoaded(MinimapRenderSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.MapImagePath) || !File.Exists(snapshot.MapImagePath))
        {
            _mapBitmap = null;
            _cachedImagePath = null;
            return;
        }

        if (string.Equals(_cachedImagePath, snapshot.MapImagePath, StringComparison.OrdinalIgnoreCase)
            && _cachedImageRevision == snapshot.Revision
            && _mapBitmap is not null)
        {
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(snapshot.MapImagePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            _mapBitmap = bmp;
            _cachedImagePath = snapshot.MapImagePath;
            _cachedImageRevision = snapshot.Revision;
        }
        catch
        {
            _mapBitmap = null;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 20 || h < 20) return;

        double corner = _isWindowedMode ? 0 : 14;
        var boundsRect = new Rect(0, 0, w, h);
        var bgBrush = new SolidColorBrush(Color.FromArgb(228, 22, 26, 34));
        bgBrush.Freeze();
        var borderPen = new Pen(new SolidColorBrush(_isEditMode ? Color.FromRgb(244, 200, 93) : Color.FromArgb(180, 148, 163, 184)), _isEditMode ? 2.2 : 1.2);
        borderPen.Freeze();

        dc.DrawRoundedRectangle(bgBrush, borderPen, boundsRect, corner, corner);

        var clip = new RectangleGeometry(new Rect(2, 2, Math.Max(1, w - 4), Math.Max(1, h - 4)), corner, corner);
        dc.PushClip(clip);

        int mapW = _mapBitmap?.PixelWidth ?? Math.Max(1, _snapshot.MapWidthPx);
        int mapH = _mapBitmap?.PixelHeight ?? Math.Max(1, _snapshot.MapHeightPx);

        ComputeViewTransform(w, h, mapW, mapH);

        if (_mapBitmap is not null)
        {
            double drawX = _lastOffsetX - _lastViewOriginX * _lastScale;
            double drawY = _lastOffsetY - _lastViewOriginY * _lastScale;
            dc.DrawImage(_mapBitmap, new Rect(drawX, drawY, mapW * _lastScale, mapH * _lastScale));
        }
        else
        {
            DrawPlaceholderGrid(dc, w, h);
        }

        DrawActiveRoute(dc);
        DrawPois(dc);
        DrawPlayerPose(dc);
        DrawSelectionBox(dc);
        DrawHudFooter(dc, w, h);

        dc.Pop();
    }

    private void ComputeViewTransform(double winW, double winH, int mapW, int mapH)
    {
        if (_snapshot.IsOverviewMode || _snapshot.Pose is null)
        {
            double scale = Math.Min((winW - 12) / Math.Max(1.0, mapW), (winH - 28) / Math.Max(1.0, mapH));
            _lastScale = Math.Max(0.05, scale);
            _lastViewOriginX = 0;
            _lastViewOriginY = 0;
            _lastOffsetX = (winW - mapW * _lastScale) * 0.5;
            _lastOffsetY = (winH - 20 - mapH * _lastScale) * 0.5;
        }
        else
        {
            // Local-follow mode centered on player pose
            double viewSpanPx = Math.Min(mapW, mapH) * 0.36;
            viewSpanPx = Math.Clamp(viewSpanPx, 180, 640);
            _lastScale = Math.Min(winW, winH) / viewSpanPx;
            _lastViewOriginX = _snapshot.Pose.X - (winW * 0.5) / _lastScale;
            _lastViewOriginY = _snapshot.Pose.Y - (winH * 0.5) / _lastScale;
            _lastOffsetX = 0;
            _lastOffsetY = 0;
        }
    }

    private Point MapToWindow(double mapX, double mapY) =>
        new(_lastOffsetX + (mapX - _lastViewOriginX) * _lastScale,
            _lastOffsetY + (mapY - _lastViewOriginY) * _lastScale);

    private Point2D WindowToMap(Point pt) =>
        new(_lastViewOriginX + (pt.X - _lastOffsetX) / Math.Max(1e-5, _lastScale),
            _lastViewOriginY + (pt.Y - _lastOffsetY) / Math.Max(1e-5, _lastScale));

    private void DrawActiveRoute(DrawingContext dc)
    {
        var path = _snapshot.ActivePath;
        if (path.Count < 2) return;

        var flatPen = new Pen(new SolidColorBrush(Color.FromRgb(168, 85, 247)), 2.2);
        flatPen.Freeze();
        var jumpPen = new Pen(new SolidColorBrush(Color.FromRgb(245, 158, 11)), 2.4)
        {
            DashStyle = new DashStyle([4, 3], 0)
        };
        jumpPen.Freeze();

        for (int i = 1; i < path.Count; i++)
        {
            var p0 = MapToWindow(path[i - 1].X, path[i - 1].Y);
            var p1 = MapToWindow(path[i].X, path[i].Y);
            dc.DrawLine(path[i].RequiresJump ? jumpPen : flatPen, p0, p1);
        }
    }

    private void DrawPois(DrawingContext dc)
    {
        if (_snapshot.Pois.Count == 0) return;

        var fruitBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        fruitBrush.Freeze();
        var plainBrush = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        plainBrush.Freeze();
        var excludedBrush = new SolidColorBrush(Color.FromArgb(140, 148, 163, 184));
        excludedBrush.Freeze();
        var doneBrush = new SolidColorBrush(Color.FromArgb(150, 96, 165, 250));
        doneBrush.Freeze();
        var ringPen = new Pen(Brushes.White, 1.0);
        ringPen.Freeze();

        foreach (var poi in _snapshot.Pois)
        {
            var pt = MapToWindow(poi.X, poi.Y);
            Brush fill = poi.Excluded ? excludedBrush
                : poi.Completed ? doneBrush
                : poi.IsFruitTree ? fruitBrush : plainBrush;
            double r = poi.Excluded ? 3.2 : 4.5;
            dc.DrawEllipse(fill, poi.Excluded ? null : ringPen, pt, r, r);
        }
    }

    private void DrawPlayerPose(DrawingContext dc)
    {
        var pose = _snapshot.Pose;
        if (pose is null) return;

        var center = MapToWindow(pose.X, pose.Y);

        // Only draw directional cone when YawKnown is true (never draw a misleading 0掳 arrow).
        if (pose.YawKnown)
        {
            double rad = pose.YawDeg * (Math.PI / 180.0);
            double coneLen = 18.0;
            double halfAngle = 24.0 * (Math.PI / 180.0);

            var tipL = new Point(center.X + Math.Sin(rad - halfAngle) * coneLen, center.Y - Math.Cos(rad - halfAngle) * coneLen);
            var tipR = new Point(center.X + Math.Sin(rad + halfAngle) * coneLen, center.Y - Math.Cos(rad + halfAngle) * coneLen);

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(center, true, true);
                ctx.LineTo(tipL, true, false);
                ctx.LineTo(tipR, true, false);
            }
            geo.Freeze();

            var coneBrush = new SolidColorBrush(Color.FromArgb(135, 251, 146, 60));
            coneBrush.Freeze();
            dc.DrawGeometry(coneBrush, null, geo);
        }

        var dotBrush = new SolidColorBrush(Color.FromRgb(249, 115, 22));
        dotBrush.Freeze();
        var dotPen = new Pen(Brushes.White, 1.8);
        dotPen.Freeze();
        dc.DrawEllipse(dotBrush, dotPen, center, 5.2, 5.2);
    }

    private void DrawSelectionBox(DrawingContext dc)
    {
        if (!_isBoxSelecting) return;
        var rect = new Rect(_boxStartScreen, _boxCurrentScreen);
        var fill = new SolidColorBrush(Color.FromArgb(55, 244, 200, 93));
        fill.Freeze();
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(244, 200, 93)), 1.5)
        {
            DashStyle = new DashStyle([3, 2], 0)
        };
        pen.Freeze();
        dc.DrawRectangle(fill, pen, rect);
    }

    private void DrawHudFooter(DrawingContext dc, double w, double h)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string modeTag = _snapshot.IsOverviewMode ? "全岛" : "跟随";
        string editTag = _isEditMode ? " · 编辑态" : "";
        string label = $"{modeTag}{editTag} | {_snapshot.CompletedCount}/{_snapshot.TotalTargetCount}";

        var barBrush = new SolidColorBrush(Color.FromArgb(180, 15, 18, 24));
        barBrush.Freeze();
        dc.DrawRectangle(barBrush, null, new Rect(0, h - 22, w, 22));

        var ft = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, _typeface, 10.5, Brushes.WhiteSmoke, dpi);
        dc.DrawText(ft, new Point(8, h - 19));

        var nText = new FormattedText("N", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, _typeface, 11, Brushes.Gold, dpi);
        dc.DrawText(nText, new Point(w - 18, 6));
    }

    private static void DrawPlaceholderGrid(DrawingContext dc, double w, double h)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(45, 148, 163, 184)), 1.0);
        pen.Freeze();
        for (double x = 24; x < w; x += 24) dc.DrawLine(pen, new Point(x, 0), new Point(x, h));
        for (double y = 24; y < h; y += 24) dc.DrawLine(pen, new Point(0, y), new Point(w, y));
    }

    private void OnMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isEditMode && !_isWindowedMode) return;

        var pos = e.GetPosition(this);
        foreach (var poi in _snapshot.Pois)
        {
            var pt = MapToWindow(poi.X, poi.Y);
            if (double.Hypot(pt.X - pos.X, pt.Y - pos.Y) <= 9.0)
            {
                PoiClicked?.Invoke(poi.Id);
                e.Handled = true;
                return;
            }
        }

        if (!_isWindowedMode && e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isEditMode && !_isWindowedMode) return;
        _isBoxSelecting = true;
        _boxStartScreen = e.GetPosition(this);
        _boxCurrentScreen = _boxStartScreen;
        CaptureMouse();
        InvalidateVisual();
    }

    private void OnMouseMoveCanvas(object sender, MouseEventArgs e)
    {
        if (!_isBoxSelecting) return;
        _boxCurrentScreen = e.GetPosition(this);
        InvalidateVisual();
    }

    private void OnMouseRightUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isBoxSelecting) return;
        _isBoxSelecting = false;
        ReleaseMouseCapture();
        _boxCurrentScreen = e.GetPosition(this);

        var p1 = WindowToMap(_boxStartScreen);
        var p2 = WindowToMap(_boxCurrentScreen);
        if (Math.Abs(_boxCurrentScreen.X - _boxStartScreen.X) >= 8 || Math.Abs(_boxCurrentScreen.Y - _boxStartScreen.Y) >= 8)
        {
            BoxSelectCompleted?.Invoke(
                Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y),
                Math.Max(p1.X, p2.X), Math.Max(p1.Y, p2.Y));
        }

        InvalidateVisual();
    }

    private void OnMouseWheelCanvas(object sender, MouseWheelEventArgs e)
    {
        if (!_isEditMode || _isWindowedMode) return;
        int delta = e.Delta > 0 ? 20 : -20;
        int next = Math.Clamp((int)Width + delta, 140, 720);
        SizeAdjusted?.Invoke(next);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
