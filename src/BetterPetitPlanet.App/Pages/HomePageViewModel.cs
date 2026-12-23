using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Integrations.Web;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class HomePageViewModel : PageViewModel, IDisposable
{
    private const string ManualCaptureConsumer = "UI.HomeManual";
    private const string PreviewCaptureConsumer = "UI.HomePreview";

    private readonly IConfigService _config;
    private readonly OfficialCoverService _covers;
    private readonly ICaptureHub _capture;
    private readonly System.Windows.Threading.Dispatcher _dispatcher;
    private string? _decodedBackgroundPath;
    private CancellationTokenSource? _previewCts;
    private bool _manualCaptureActive;
    private bool _initialAutoStarted;
    private bool _disposed;

    [ObservableProperty] private BitmapSource? _localBackground;
    [ObservableProperty] private string? _officialVideoLocalPath;
    [ObservableProperty] private string _officialBackgroundURL = new OfficialCoverVisuals().BackgroundURL;
    [ObservableProperty] private bool _isHoYoPlayBackground;
    [ObservableProperty] private bool _isDynamicBackgroundEnabled;
    [ObservableProperty] private CaptureState _captureState;
    [ObservableProperty] private bool _isPreviewOpen;
    [ObservableProperty] private PreviewFrame? _liveFrame;

    public string OfficialForegroundURL { get; } = new OfficialCoverVisuals().ForegroundURL;
    public string OfficialStarrySkyURL { get; } = new OfficialCoverVisuals().StarrySkyURL;

    public IReadOnlyList<LocalizedChoice<CaptureMode>> CaptureModes { get; }
    public IReadOnlyList<LocalizedChoice<int>> InferenceDevices { get; }

    public HomePageViewModel(UILocalization text, AppLifetime lifetime, IConfigService config,
        OfficialCoverService covers, ICaptureHub capture) : base(text, lifetime)
    {
        _config = config;
        _covers = covers;
        _capture = capture;
        _dispatcher = Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
        _captureState = capture.State;

        CaptureModes = text.Choices(Enum.GetValues<CaptureMode>(), "UI.Capture.");
        InferenceDevices =
        [
            text.Choice(0, "UI.Home.InferenceDevice.DirectML"),
            text.Choice(-1, "UI.Home.InferenceDevice.CPU")
        ];

        _capture.StateChanged += OnCaptureStateChanged;
    }

    public bool IsManualCaptureActive => _manualCaptureActive;
    public bool IsCapturing => _manualCaptureActive || CaptureState.Status is CaptureStatus.Capturing or CaptureStatus.Starting;
    public string CaptureButtonText => Text.Get(_manualCaptureActive ? "UI.Home.CaptureStop" : "UI.Home.CaptureStart");
    public SymbolRegular CaptureButtonSymbol => _manualCaptureActive ? SymbolRegular.Stop24 : SymbolRegular.Play24;
    public string PreviewButtonText => Text.Get(IsPreviewOpen ? "UI.Home.PreviewHide" : "UI.Home.PreviewShow");

    public string CaptureStatusDescription
    {
        get
        {
            if (!_manualCaptureActive && CaptureState.Status == CaptureStatus.Idle)
                return Text.Get("UI.Home.CaptureIdleHint");
            string status = Text.Get($"UI.Capture.{CaptureState.Status}");
            if (CaptureState.Backend is { } backend)
                status = $"{status} · {Text.Get($"UI.Capture.{backend}")}";
            if (CaptureState.Reason.Code != CaptureReasonCode.None)
                status = $"{status} · {Text.Get($"UI.Capture.Reason.{CaptureState.Reason.Code}")}";
            return status;
        }
    }

    public bool AutoStartCapture
    {
        get => _config.Config.General.AutoStartCapture;
        set
        {
            if (value == AutoStartCapture) return;
            TryChange(() => _config.Update(c => c with { General = c.General with { AutoStartCapture = value } }));
            OnPropertyChanged();
        }
    }

    public CaptureMode CaptureMode
    {
        get => _config.Config.General.CaptureMode;
        set
        {
            if (value == CaptureMode) return;
            TryChange(() => _config.Update(c => c with { General = c.General with { CaptureMode = value } }));
            OnPropertyChanged();
        }
    }

    public bool HDRToSDR
    {
        get => _config.Config.General.EnableHDRToSDR;
        set
        {
            if (value == HDRToSDR) return;
            TryChange(() => _config.Update(c => c with { General = c.General with { EnableHDRToSDR = value } }));
            OnPropertyChanged();
        }
    }

    public int InferenceDeviceId
    {
        get => _config.Config.General.DirectMLDeviceId < 0 ? -1 : 0;
        set
        {
            int normalized = value < 0 ? -1 : 0;
            if (normalized == InferenceDeviceId) return;
            TryChange(() => _config.Update(c => c with { General = c.General with { DirectMLDeviceId = normalized } }));
            OnPropertyChanged();
        }
    }

    public void StartInitialCaptureOnce()
    {
        if (_initialAutoStarted || _disposed || !_config.Config.General.AutoStartCapture)
            return;
        _initialAutoStarted = true;
        if (!_manualCaptureActive)
        {
            _manualCaptureActive = true;
            _capture.AcquireSession(ManualCaptureConsumer);
            CaptureState = _capture.State;
            NotifyCaptureUi();
        }
    }

    [RelayCommand]
    private void ToggleCapture()
    {
        if (_disposed) return;
        if (_manualCaptureActive)
        {
            _manualCaptureActive = false;
            _capture.ReleaseSession(ManualCaptureConsumer);
        }
        else
        {
            _manualCaptureActive = true;
            _capture.AcquireSession(ManualCaptureConsumer);
        }
        CaptureState = _capture.State;
        NotifyCaptureUi();
    }

    [RelayCommand]
    private void TogglePreview()
    {
        if (_disposed) return;
        IsPreviewOpen = !IsPreviewOpen;
        if (IsPreviewOpen)
            StartPreviewLoop();
        else
            StopPreviewLoop();
        OnPropertyChanged(nameof(PreviewButtonText));
    }

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        IsDynamicBackgroundEnabled = _config.Config.General.EnableHomeDynamicBackground;
        CaptureState = _capture.State;
        NotifyCaptureUi();
        OnPropertiesChanged(nameof(AutoStartCapture), nameof(CaptureMode), nameof(HDRToSDR), nameof(InferenceDeviceId));
        if (IsPreviewOpen)
            StartPreviewLoop();

        await ShowCoverAsync(_covers.GetCachedVisuals(), token);
        var visuals = await _covers.FetchLatestCoverVisualsAsync(token, IsDynamicBackgroundEnabled,
            poster => _dispatcher.InvokeAsync(() => ShowCoverAsync(poster, token),
                System.Windows.Threading.DispatcherPriority.Normal, token).Task.Unwrap());
        await ShowCoverAsync(visuals, token);
    }

    protected override void OnLeave()
    {
        StopPreviewLoop();
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        NotifyCaptureUi();
        OnPropertyChanged(nameof(PreviewButtonText));
    }

    partial void OnCaptureStateChanged(CaptureState value) => NotifyCaptureUi();

    private void NotifyCaptureUi() => OnPropertiesChanged(
        nameof(IsManualCaptureActive), nameof(IsCapturing), nameof(CaptureButtonText),
        nameof(CaptureButtonSymbol), nameof(CaptureStatusDescription));

    private void OnCaptureStateChanged(object? sender, CaptureState state)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (!_disposed) CaptureState = state;
        });
    }

    private void StartPreviewLoop()
    {
        StopPreviewLoop();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        _previewCts = cts;
        _ = Lifetime.TrackAsync(RunPreviewAsync(cts.Token));
    }

    private void StopPreviewLoop()
    {
        var cts = Interlocked.Exchange(ref _previewCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        LiveFrame = null;
    }

    private async Task RunPreviewAsync(CancellationToken token)
    {
        _capture.AcquireSession(PreviewCaptureConsumer);
        try
        {
            long seq = 0;
            long gen = -1;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            do
            {
                token.ThrowIfCancellationRequested();
                CaptureState = _capture.State;
                long curGen = _capture.CurrentGeneration;
                if (gen != curGen)
                {
                    LiveFrame = null;
                    gen = curGen;
                }
                if (CaptureState.Status != CaptureStatus.Capturing)
                {
                    LiveFrame = null;
                }
                else
                {
                    var next = await Task.Run(() =>
                    {
                        using var r = _capture.TryAcquireLatestFrame(seq);
                        return r is not null && _capture.CapturePreview(r, 760) is { } frame
                            ? (frame.FrameSeq, frame.Generation, PreviewFrame.FromCapture(frame))
                            : ((long, long, PreviewFrame)?)null;
                    }, token);
                    if (next is { } pub && pub.Item2 == _capture.CurrentGeneration && _capture.State.Status == CaptureStatus.Capturing)
                    {
                        LiveFrame = pub.Item3;
                        seq = pub.Item1;
                        gen = pub.Item2;
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await _capture.ReleaseSessionAsync(PreviewCaptureConsumer);
        }
    }

    private async Task ShowCoverAsync(OfficialCoverVisuals visuals, CancellationToken token)
    {
        BitmapSource? image = null;
        if (visuals.LocalBackgroundPath is { } path)
        {
            try
            {
                image = path == _decodedBackgroundPath && LocalBackground is { } decoded
                    ? decoded : await Task.Run(() => RemoteImageLoader.Decode(path, 1600), token);
            }
            catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException)
            {
                Trace.TraceWarning("HoYoPlay poster decoding failed: {0}", error.GetType().Name);
            }
        }
        token.ThrowIfCancellationRequested();
        OfficialBackgroundURL = image is null ? visuals.BackgroundURL : "";
        LocalBackground = image;
        _decodedBackgroundPath = image is null ? null : visuals.LocalBackgroundPath;
        IsHoYoPlayBackground = visuals.IsHoYoPlayBackground;
        OfficialVideoLocalPath = visuals.LocalVideoPath;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _capture.StateChanged -= OnCaptureStateChanged;
        StopPreviewLoop();
        if (_manualCaptureActive)
        {
            _manualCaptureActive = false;
            _capture.ReleaseSession(ManualCaptureConsumer);
        }
    }
}
