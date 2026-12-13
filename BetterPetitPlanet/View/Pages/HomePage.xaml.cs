using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.ChildSession;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BetterPetitPlanet.ViewModel.Pages;
using Serilog;

namespace BetterPetitPlanet.View.Pages;

public partial class HomePage : Page
{
    public HomePageViewModel ViewModel { get; }

    private Window? _hostWindow;
    private bool _isPageLoaded;
    private bool _isWindowMinimized;
    private bool _isFirstFrameRendered;
    private string? _loadedVideoPath;
    private double _videoAspectRatio = 16.0 / 9.0;
    private double _lastClipWidth;
    private double _lastClipHeight;

    public HomePage(HomePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = ViewModel;
        InitializeComponent();
        if (App.Role == ChildSessionRole.Child) DesktopCard.Visibility = Visibility.Collapsed;

        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    private void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        if (App.Role == ChildSessionRole.Host) CheckDesktop();
        _isPageLoaded = true;
        AttachWindowStateTracking();
        UpdateVideoPlaybackState();
    }

    private bool CheckDesktop()
    {
        var issues = ChildSessionEnvironmentCheck.Collect();
        bool ready = issues.Count == 0;
        DesktopLight.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            ready ? "PetitAccentGreenBrush" : "PetitAccentCoralBrush");
        DesktopHint.Text = ready ? "环境就绪 · 后台挂机" : issues[0].Title + " · 查看详情";
        DesktopCard.ToolTip = ready ? "在独立桌面运行游戏与助手，F12 同时急停"
            : string.Join("\n\n", issues.Select(x => x.Title + "\n" + x.Detail));
        CopyFix.Tag = issues.FirstOrDefault(i => i.Command != null)?.Command;
        CopyFix.ToolTip = CopyFix.Tag;
        CopyFix.Visibility = CopyFix.Tag == null ? Visibility.Collapsed : Visibility.Visible;
        OpenDesktop.Content = ready ? "打开分身" : "查看详情";
        return ready;
    }

    private void CheckDesktop_Click(object sender, RoutedEventArgs e) => CheckDesktop();

    private void CopyFix_Click(object sender, RoutedEventArgs e)
    {
        try { if (CopyFix.Tag is string command) Clipboard.SetText(command); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "复制失败"); }
    }

    private async void OpenDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckDesktop())
        {
            MessageBox.Show(Window.GetWindow(this), DesktopCard.ToolTip.ToString(), "分身环境检查");
            return;
        }
        OpenDesktop.IsEnabled = false;
        try { await App.GetService<ChildSessionService>().StartAsync(); }
        catch (Exception ex)
        {
            Log.Error(ex, "启动桌面分身失败");
            MessageBox.Show(Window.GetWindow(this), ex.Message, "分身启动失败");
        }
        finally { OpenDesktop.IsEnabled = true; }
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = false;
        DetachWindowStateTracking();
        PauseVideo();
    }

    private void AttachWindowStateTracking()
    {
        var window = Window.GetWindow(this);
        if (window == null) return;
        if (ReferenceEquals(_hostWindow, window)) return;

        DetachWindowStateTracking();
        _hostWindow = window;
        _isWindowMinimized = window.WindowState == WindowState.Minimized;
        _hostWindow.StateChanged += HostWindow_StateChanged;
        _hostWindow.Closed += HostWindow_Closed;
    }

    private void DetachWindowStateTracking()
    {
        if (_hostWindow != null)
        {
            _hostWindow.StateChanged -= HostWindow_StateChanged;
            _hostWindow.Closed -= HostWindow_Closed;
            _hostWindow = null;
        }
    }

    private void HostWindow_StateChanged(object? sender, EventArgs e)
    {
        if (_hostWindow == null) return;
        _isWindowMinimized = _hostWindow.WindowState == WindowState.Minimized;
        UpdateVideoPlaybackState();
    }

    private void HostWindow_Closed(object? sender, EventArgs e)
    {
        DetachWindowStateTracking();
        OfficialCoverVideo.Dispose();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HomePageViewModel.OfficialVideoLocalPath)
            or nameof(HomePageViewModel.IsDynamicBackgroundEnabled)
            or nameof(HomePageViewModel.IsCapturing))
        {
            if (Dispatcher.CheckAccess())
            {
                UpdateVideoPlaybackState();
            }
            else
            {
                Dispatcher.BeginInvoke(UpdateVideoPlaybackState);
            }
        }
    }

    private void UpdateVideoPlaybackState()
    {
        UpdateBannerHeightForAspectRatio(BannerCard.ActualWidth);

        if (!ViewModel.IsDynamicBackgroundEnabled)
        {
            UnloadVideo();
            return;
        }

        var path = ViewModel.OfficialVideoLocalPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            UnloadVideo();
            return;
        }

        bool shouldPlay = _isPageLoaded && !_isWindowMinimized && !ViewModel.IsCapturing;

        if (!string.Equals(_loadedVideoPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _loadedVideoPath = path;
            _isFirstFrameRendered = false;
            StaticFallbackLayer.Visibility = Visibility.Visible;
            SetVideoOpacityImmediate(0);
            try
            {
                OfficialCoverVideo.Open(path, autoPlay: shouldPlay);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "加载 HoYoPlay 动态背景视频失败，已回退静态图: {Path}", path);
                UnloadVideo();
            }
            return;
        }

        if (shouldPlay)
        {
            OfficialCoverVideo.Play();
            if (_isFirstFrameRendered && OfficialCoverVideo.Opacity < 0.9)
            {
                FadeInVideo();
            }
        }
        else
        {
            PauseVideo();
        }
    }

    private void PauseVideo()
    {
        OfficialCoverVideo.Pause();
    }

    private void UnloadVideo()
    {
        _loadedVideoPath = null;
        _isFirstFrameRendered = false;
        StaticFallbackLayer.Visibility = Visibility.Visible;
        SetVideoOpacityImmediate(0);
        OfficialCoverVideo.StopAndUnload();
    }

    private void SetVideoOpacityImmediate(double opacity)
    {
        OfficialCoverVideo.BeginAnimation(OpacityProperty, null);
        OfficialCoverVideo.Opacity = opacity;
    }

    private void FadeInVideo()
    {
        var fade = new DoubleAnimation
        {
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(350),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            // 视频完全覆盖后折叠底层静态图，避免每帧重复合成
            if (_isFirstFrameRendered && OfficialCoverVideo.Opacity >= 0.99 && ViewModel.IsDynamicBackgroundEnabled)
            {
                StaticFallbackLayer.Visibility = Visibility.Collapsed;
            }
        };
        OfficialCoverVideo.BeginAnimation(OpacityProperty, fade);
    }

    private void OfficialCoverVideo_MediaOpened(object? sender, EventArgs e)
    {
        if (OfficialCoverVideo.NaturalVideoWidth > 0 && OfficialCoverVideo.NaturalVideoHeight > 0)
        {
            _videoAspectRatio = (double)OfficialCoverVideo.NaturalVideoWidth / OfficialCoverVideo.NaturalVideoHeight;
            UpdateBannerHeightForAspectRatio(BannerCard.ActualWidth);
        }
    }

    private void OfficialCoverVideo_FirstFrameRendered(object? sender, EventArgs e)
    {
        _isFirstFrameRendered = true;
        if (_isPageLoaded && !_isWindowMinimized && ViewModel.IsDynamicBackgroundEnabled && !ViewModel.IsCapturing)
        {
            FadeInVideo();
        }
        else
        {
            PauseVideo();
        }
    }

    private void OfficialCoverVideo_MediaFailed(object? sender, string message)
    {
        Log.Warning("HoYoPlay 动态背景视频解码失败，已自动回退到静态主视觉图: {Message}", message);
        UnloadVideo();
    }

    private void BannerCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && e.NewSize.Width > 0)
        {
            UpdateBannerHeightForAspectRatio(e.NewSize.Width);
        }

        if (sender is UIElement element && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            if (Math.Abs(e.NewSize.Width - _lastClipWidth) >= 1 || Math.Abs(e.NewSize.Height - _lastClipHeight) >= 1)
            {
                _lastClipWidth = e.NewSize.Width;
                _lastClipHeight = e.NewSize.Height;
                var clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 10, 10);
                clip.Freeze();
                element.Clip = clip;
            }
        }
    }

    private void UpdateBannerHeightForAspectRatio(double width)
    {
        if (!ViewModel.IsDynamicBackgroundEnabled)
        {
            if (Math.Abs(BannerCard.Height - 200) >= 1)
            {
                BannerCard.Height = 200;
            }
            return;
        }

        if (width <= 0 || _videoAspectRatio <= 0) return;

        double maxHeight = _hostWindow is { ActualHeight: > 0 }
            ? Math.Max(420, _hostWindow.ActualHeight * 0.62)
            : 560;
        double targetHeight = Math.Clamp(Math.Round(width / _videoAspectRatio), 320, maxHeight);

        if (Math.Abs(BannerCard.Height - targetHeight) >= 2)
        {
            BannerCard.Height = targetHeight;
        }
    }
}
