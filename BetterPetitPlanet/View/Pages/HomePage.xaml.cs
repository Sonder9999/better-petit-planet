using System;
using System.ComponentModel;
using System.IO;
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
    private bool _isMediaOpened;
    private string? _loadedVideoPath;
    private double _videoAspectRatio = 5000.0 / 2160.0;

    public HomePage(HomePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = ViewModel;
        InitializeComponent();

        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    private void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = true;
        AttachWindowStateTracking();
        UpdateVideoPlaybackState();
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
    }

    private void DetachWindowStateTracking()
    {
        if (_hostWindow != null)
        {
            _hostWindow.StateChanged -= HostWindow_StateChanged;
            _hostWindow = null;
        }
    }

    private void HostWindow_StateChanged(object? sender, EventArgs e)
    {
        if (_hostWindow == null) return;
        _isWindowMinimized = _hostWindow.WindowState == WindowState.Minimized;
        UpdateVideoPlaybackState();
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
            _isMediaOpened = false;
            SetVideoOpacityImmediate(0);
            try
            {
                OfficialCoverVideo.Stop();
                OfficialCoverVideo.Source = new Uri(path, UriKind.Absolute);
                if (shouldPlay)
                {
                    OfficialCoverVideo.Play();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "加载官网动态背景视频失败，已回退静态图: {Path}", path);
                UnloadVideo();
            }
            return;
        }

        if (shouldPlay)
        {
            try
            {
                OfficialCoverVideo.Play();
                if (_isMediaOpened && OfficialCoverVideo.Opacity < 0.9)
                {
                    FadeInVideo();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "恢复播放官网动态背景视频失败");
            }
        }
        else
        {
            PauseVideo();
        }
    }

    private void PauseVideo()
    {
        try
        {
            if (OfficialCoverVideo.Source != null)
            {
                OfficialCoverVideo.Pause();
            }
        }
        catch
        {
            // Ignored
        }
    }

    private void UnloadVideo()
    {
        _loadedVideoPath = null;
        _isMediaOpened = false;
        SetVideoOpacityImmediate(0);
        try
        {
            OfficialCoverVideo.Stop();
            OfficialCoverVideo.Source = null;
        }
        catch
        {
            // Ignored
        }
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
            Duration = TimeSpan.FromMilliseconds(450),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        OfficialCoverVideo.BeginAnimation(OpacityProperty, fade);
    }

    private void OfficialCoverVideo_MediaOpened(object sender, RoutedEventArgs e)
    {
        _isMediaOpened = true;
        if (OfficialCoverVideo.NaturalVideoWidth > 0 && OfficialCoverVideo.NaturalVideoHeight > 0)
        {
            _videoAspectRatio = (double)OfficialCoverVideo.NaturalVideoWidth / OfficialCoverVideo.NaturalVideoHeight;
            UpdateBannerHeightForAspectRatio(BannerCard.ActualWidth);
        }

        if (_isPageLoaded && !_isWindowMinimized && ViewModel.IsDynamicBackgroundEnabled && !ViewModel.IsCapturing)
        {
            FadeInVideo();
        }
        else
        {
            PauseVideo();
        }
    }

    private void OfficialCoverVideo_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (!_isPageLoaded || _isWindowMinimized || !ViewModel.IsDynamicBackgroundEnabled || ViewModel.IsCapturing)
        {
            return;
        }

        try
        {
            OfficialCoverVideo.Position = TimeSpan.Zero;
            OfficialCoverVideo.Play();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "循环播放官网动态背景视频时出现异常");
        }
    }

    private void OfficialCoverVideo_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        Log.Warning(e.ErrorException, "官网动态背景视频解码失败，已自动回退到静态主视觉图");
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
            element.Clip = new RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 10, 10);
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
            ? Math.Max(460, _hostWindow.ActualHeight * 0.72)
            : 680;
        double targetHeight = Math.Clamp(Math.Round(width / _videoAspectRatio), 340, maxHeight);

        if (Math.Abs(BannerCard.Height - targetHeight) >= 2)
        {
            BannerCard.Height = targetHeight;
        }
    }
}
