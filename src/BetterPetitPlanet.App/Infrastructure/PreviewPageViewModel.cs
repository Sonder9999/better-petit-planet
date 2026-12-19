using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.App.Infrastructure;

public abstract partial class PreviewPageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture)
    : PageViewModel(text, lifetime)
{
    protected ICaptureHub Capture { get; } = capture;
    public virtual double PreviewHeight => 228;
    protected virtual int PreviewWidth => 800;

    [ObservableProperty] private PreviewFrame? _liveFrame;
    [ObservableProperty] private CaptureState _captureState = new(CaptureStatus.Idle);

    public string CaptureStatusText => Text.Get($"UI.Capture.{CaptureState.Status}");
    public string CaptureBackendText => CaptureState.Backend is { } backend ? Text.Get($"UI.Capture.{backend}") : "";
    public string CaptureReasonText => CaptureState.Reason.Code == CaptureReasonCode.None
        ? "" : Text.Get($"UI.Capture.Reason.{CaptureState.Reason.Code}");

    partial void OnCaptureStateChanged(CaptureState value) =>
        OnPropertiesChanged(nameof(CaptureStatusText), nameof(CaptureBackendText), nameof(CaptureReasonText));

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(CaptureStatusText), nameof(CaptureBackendText), nameof(CaptureReasonText));
    }

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        string consumer = $"UI.{GetType().Name}";
        Capture.AcquireSession(consumer);

        try
        {
            long frameSeq = 0;
            long generation = -1;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(170));
            do
            {
                token.ThrowIfCancellationRequested();
                CaptureState = Capture.State;
                OnPreviewTick();
                long currentGeneration = Capture.CurrentGeneration;
                if (generation != currentGeneration)
                {
                    LiveFrame = null;
                    generation = currentGeneration;
                }
                if (CaptureState.Status != CaptureStatus.Capturing)
                    LiveFrame = null;
                else
                {
                    var next = await Task.Run(() => ReadPreview(frameSeq), token);
                    token.ThrowIfCancellationRequested();
                    if (next is { } publication)
                    {
                        var current = Capture.State;
                        if (publication.Generation == Capture.CurrentGeneration && current.Status == CaptureStatus.Capturing)
                        {
                            LiveFrame = publication.Frame;
                            frameSeq = publication.Seq;
                            generation = publication.Generation;
                        }
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        finally
        {
            await Capture.ReleaseSessionAsync(consumer);
        }
    }

    protected override void OnLeave() => LiveFrame = null;
    protected virtual void OnPreviewTick() { }

    protected virtual (long Seq, long Generation, PreviewFrame Frame)? ReadPreview(long after)
    {
        using var reference = Capture.TryAcquireLatestFrame(after);
        return reference is not null && Capture.CapturePreview(reference, PreviewWidth) is { } frame
            ? (frame.FrameSeq, frame.Generation, PreviewFrame.FromCapture(frame)) : null;
    }
}
