using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.GameTask.Music.Rendering;
using BetterPetitPlanet.ViewModel.Pages;

namespace BetterPetitPlanet.View.Pages;

public partial class InstrumentSkinPage : Page
{
    private static readonly MusicOverlayLayoutConfig PreviewLayout = new()
    {
        X = 0.0,
        Y = 0.0,
        Width = 1.0,
        Height = 1.0,
        Scale = 1.0,
        JudgementLine = 0.78
    };

    private readonly MusicPreviewSource _gpuPreviewSource = new(loopDurationMs: 9000.0);
    private readonly DispatcherTimer _gpuTickTimer;
    private bool _isLoaded;
    private bool _usingGpu;

    public InstrumentSkinPageViewModel ViewModel { get; }

    public InstrumentSkinPage(InstrumentSkinPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        _gpuPreviewSource.Seek(2400.0);
        _gpuTickTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };
        _gpuTickTimer.Tick += OnGpuPreviewTick;

        viewModel.DemoResetRequested += OnDemoResetRequested;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private bool CanUseGpuPreview()
    {
        string skinId = ViewModel.PreviewSkin?.Id ?? ViewModel.SelectedSkin?.Info.Id ?? "default";
        return MusicOverlayPresenter.IsGpuSupportedSkin(skinId)
               && GpuPlayfieldPreview.Host?.Failure == null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isLoaded) return;

        if (e.PropertyName is nameof(InstrumentSkinPageViewModel.PreviewSkin)
            or nameof(InstrumentSkinPageViewModel.PreviewOverlayConfig)
            or nameof(InstrumentSkinPageViewModel.IsDemoPlaying))
        {
            SyncPreviewBackendAndParameters();
        }
    }

    private void OnDemoResetRequested(object? sender, EventArgs e)
    {
        _gpuPreviewSource.Seek(2400.0);
        if (_usingGpu)
        {
            PublishGpuSnapshot();
        }
        else
        {
            LivePlayfieldPreview.ResetDemo();
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        GpuPlayfieldPreview.SetChartIndex(_gpuPreviewSource.ChartIndex);
        SyncPreviewBackendAndParameters();
        _ = ViewModel.OnPageLoadedAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _gpuTickTimer.Stop();
        _gpuPreviewSource.Pause();
        LivePlayfieldPreview.IsPlaying = false;
        GpuPlayfieldPreview.Reset();
        GpuPlayfieldPreview.ReleaseSkinResources();
        ViewModel.OnPageUnloaded();
    }

    private void SyncPreviewBackendAndParameters()
    {
        bool useGpu = CanUseGpuPreview();
        _usingGpu = useGpu;

        if (useGpu)
        {
            LivePlayfieldPreview.IsPlaying = false;
            LivePlayfieldPreview.Visibility = Visibility.Collapsed;

            if (GpuPlayfieldPreview.Visibility != Visibility.Visible)
            {
                GpuPlayfieldPreview.Visibility = Visibility.Visible;
                GpuPlayfieldPreview.SetChartIndex(_gpuPreviewSource.ChartIndex);
            }

            var cfg = ViewModel.PreviewOverlayConfig ?? new MusicOverlayConfig();
            GpuPlayfieldPreview.SetParameters(
                PreviewLayout,
                cfg.Effects ?? new MusicOverlayEffectsConfig(),
                cfg.FallDurationMs,
                0,
                ViewModel.PreviewSkin);

            if (ViewModel.IsDemoPlaying)
            {
                _gpuPreviewSource.Start();
                if (!_gpuTickTimer.IsEnabled)
                    _gpuTickTimer.Start();
            }
            else
            {
                _gpuTickTimer.Stop();
                _gpuPreviewSource.Pause();
            }

            PublishGpuSnapshot();
            UpdateBackendBadge(isGpu: true);
        }
        else
        {
            _gpuTickTimer.Stop();
            _gpuPreviewSource.Pause();
            GpuPlayfieldPreview.Visibility = Visibility.Collapsed;
            GpuPlayfieldPreview.Reset();
            GpuPlayfieldPreview.ReleaseSkinResources();

            LivePlayfieldPreview.Visibility = Visibility.Visible;
            LivePlayfieldPreview.IsPlaying = ViewModel.IsDemoPlaying;
            UpdateBackendBadge(isGpu: false);
        }
    }

    private void OnGpuPreviewTick(object? sender, EventArgs e)
    {
        if (!_isLoaded || !_usingGpu)
            return;

        if (GpuPlayfieldPreview.Host?.Failure != null)
        {
            SyncPreviewBackendAndParameters();
            return;
        }

        PublishGpuSnapshot();
    }

    private void PublishGpuSnapshot()
    {
        double nowMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
        var snapshot = _gpuPreviewSource.CaptureSnapshot(nowMs);
        GpuPlayfieldPreview.UpdateSnapshot(snapshot);
    }

    private void UpdateBackendBadge(bool isGpu)
    {
        PreviewBackendLabel.Text = isGpu ? "GPU 加速" : "WPF 渲染";
        PreviewBackendLabel.Foreground = new SolidColorBrush(isGpu
            ? Color.FromRgb(0x8D, 0xE9, 0xD5)
            : Color.FromRgb(0xF4, 0xC8, 0x5D));
        PreviewBackendBadge.Background = new SolidColorBrush(isGpu
            ? Color.FromArgb(0x33, 0x45, 0xB8, 0xA1)
            : Color.FromArgb(0x33, 0xF4, 0xC8, 0x5D));
        PreviewBackendBadge.BorderBrush = new SolidColorBrush(isGpu
            ? Color.FromArgb(0x55, 0x45, 0xB8, 0xA1)
            : Color.FromArgb(0x55, 0xF4, 0xC8, 0x5D));
    }
}
