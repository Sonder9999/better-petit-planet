using System;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Capture;
using System.Diagnostics;

namespace BetterPetitPlanet.App.Pages;

public partial class HomePage : Page
{
    public HomePageViewModel ViewModel { get; }

    private readonly ICaptureHub _capture;
    private Window? _hostWindow;
    private bool _isPageLoaded;
    private bool _isWindowMinimized;
    private bool _isFirstFrameRendered;
    private string? _loadedVideoPath;
    private double _videoAspectRatio = 16.0 / 9.0;
    private double _lastClipWidth;
    private double _lastClipHeight;

    public HomePage(HomePageViewModel viewModel, ICaptureHub capture)
    {
        _capture = capture;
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
        _capture.StateChanged += CaptureStateChanged;
        ViewModel.OnNavigatedTo();
        AttachWindowStateTracking();
        UpdateVideoPlaybackState();
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = false;
        _capture.StateChanged -= CaptureStateChanged;
        ViewModel.OnNavigatedFrom();
        UnloadVideo();
    }

    private void CaptureStateChanged(object? sender, CaptureState state) =>
        Dispatcher.BeginInvoke(UpdateVideoPlaybackState);

    private bool CanPlayVideo => _isPageLoaded && !_isWindowMinimized &&
        _capture.State.Status != CaptureStatus.Capturing;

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
            or nameof(HomePageViewModel.IsDynamicBackgroundEnabled))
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

        if (!_isPageLoaded || !ViewModel.IsDynamicBackgroundEnabled)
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

        bool shouldPlay = CanPlayVideo;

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
                Trace.TraceWarning("HoYoPlay cover playback failed: {0}", ex.Message);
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

    private void OpenOfficialWebsite_Click(object sender, RoutedEventArgs e) =>
        ShellLinks.OpenURL("https://bpp.hodaru.com");

    private void OpenGitHub_Click(object sender, RoutedEventArgs e) =>
        ShellLinks.OpenURL("https://github.com/Sonder9999/better-petit-planet");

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
        if (CanPlayVideo && ViewModel.IsDynamicBackgroundEnabled)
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
        Trace.TraceWarning("HoYoPlay cover decoding failed: {0}", message);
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
            if (Math.Abs(BannerCard.Height - 188) >= 1)
            {
                BannerCard.Height = 188;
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
