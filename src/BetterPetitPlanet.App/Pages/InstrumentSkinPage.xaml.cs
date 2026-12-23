using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BetterPetitPlanet.App.Pages;

public partial class InstrumentSkinPage : Page
{
    private readonly InstrumentSkinPageViewModel _viewModel;
    private bool _active;
    private bool _gpuFailed;
    private bool _renderingHooked;
    private TimeSpan? _lastRender;

    public InstrumentSkinPage(InstrumentSkinPageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        IsVisibleChanged += (_, _) => SyncPreview();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_active) return;
        _active = true;
        _gpuFailed = false;
        _viewModel.DemoResetRequested += OnDemoResetRequested;
        _viewModel.PropertyChanged += OnSettingsChanged;
        _viewModel.OnNavigatedTo();
        SyncPreview();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _active = false;
        DetachRendering();
        _viewModel.PropertyChanged -= OnSettingsChanged;
        _viewModel.DemoResetRequested -= OnDemoResetRequested;
        _viewModel.OnNavigatedFrom();
        SyncPreview();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(_viewModel.PreviewSkin) or nameof(_viewModel.PreviewRenderStyle)
            or nameof(_viewModel.IsDemoPlaying))
            SyncPreview();
    }

    private void OnDemoResetRequested(object? sender, EventArgs e)
    {
        LivePlayfieldPreview.ResetDemo();
        RenderPreview();
    }

    private void OnPreviewSizeChanged(object sender, SizeChangedEventArgs e) => RenderPreview();

    private void AttachRendering()
    {
        if (_renderingHooked) return;
        CompositionTarget.Rendering += OnCompositionRendering;
        _renderingHooked = true;
    }

    private void DetachRendering()
    {
        if (!_renderingHooked) return;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _renderingHooked = false;
        _lastRender = null;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs args && _lastRender == args.RenderingTime)
            return;
        if (e is RenderingEventArgs cur)
            _lastRender = cur.RenderingTime;
        RenderPreview();
    }

    private void SyncPreview()
    {
        bool visible = _active && IsVisible;
        DetachRendering();
        LivePlayfieldPreview.IsPlaying = visible && _viewModel.IsDemoPlaying;
        LivePlayfieldPreview.Visibility = _gpuFailed ? Visibility.Visible : Visibility.Collapsed;
        GPUPreview.Visibility = visible && !_gpuFailed ? Visibility.Visible : Visibility.Collapsed;
        PreviewBackendLabel.SetResourceReference(TextBlock.TextProperty,
            _gpuFailed ? "UI.Instrument.Skin.WPF" : "UI.Instrument.Skin.GPU");
        if (!visible || _gpuFailed)
            GPUPreview.ReleaseResources();
        else
            RenderPreview();
    }

    private void RenderPreview()
    {
        if (!_active || !IsVisible || _gpuFailed || GPUPreview.ActualWidth < 1 || GPUPreview.ActualHeight < 1)
            return;
        try
        {
            bool presented = GPUPreview.TryRender(LivePlayfieldPreview.Source, _viewModel.PreviewRenderStyle, _viewModel.PreviewSkin);
            if (!presented || _viewModel.IsDemoPlaying)
                AttachRendering();
            else
                DetachRendering();
        }
        catch (Exception error)
        {
            Trace.TraceWarning("InstrumentPreviewGPUFailed ErrorType={0} HRESULT={1:X8}", error.GetType().Name, error.HResult);
            _gpuFailed = true;
            SyncPreview();
        }
    }
}
