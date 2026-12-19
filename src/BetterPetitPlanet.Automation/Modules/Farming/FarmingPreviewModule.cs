using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.Farming;

public sealed record FarmingTelemetry(CaptureFrameInfo Frame, ImmutableArray<VisionModelCount> Models,
    ImmutableArray<VisionOverlayBox> Boxes, CaptureFrame? Preview = null) : AutomationTelemetry;

public abstract class FarmingPreviewModule(string moduleId, string localizationKey, ImmutableArray<string> modelKeys,
    YOLOModelManager models, TimeProvider clock) : IAutomationModule
{
    private const int PreviewCadenceMs = 150;
    private Task<FarmingTelemetry?>? _analysis;
    private FarmingTelemetry? _latest;
    private long? _lastRead;
    private long? _generation;

    public string ModuleId => moduleId;
    public string LocalizationKey => localizationKey;
    public virtual AutomationCapabilities RequiredCapabilities => AutomationCapabilities.Capture | AutomationCapabilities.Perception;
    public bool SupportsStaminaGuard => false;
    public virtual bool ReceivesInterruptions => false;
    public virtual int DefaultCadenceMs => PreviewCadenceMs;
    public virtual InputPriority InputPriority => InputPriority.Background;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene;

    public bool ConfirmsSafePhase(PerceptionSnapshot snapshot) => SceneGuard.IsPlayable(snapshot);

    public virtual ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context) =>
        ValueTask.FromResult(new AutomationTickResult { Telemetry = ReadPreview(context) });

    public virtual void OnRunEnded(AutomationRunId run) => ResetPreview();

    protected FarmingTelemetry ReadPreview(AutomationTickContext context)
    {
        var frame = context.Frame;
        bool requiresPlayableScene = RequiredCapabilities.HasFlag(AutomationCapabilities.Input);
        if (frame is null || (requiresPlayableScene && (!SceneGuard.IsPlayable(context.Perception) || frame.Info != context.Perception!.Frame)))
        {
            ResetPreview();
            return new(frame?.Info ?? default, [], []);
        }
        if (_generation != frame.Info.Generation)
        {
            ResetPreview();
            _generation = frame.Info.Generation;
        }
        if (_analysis is { IsCompletedSuccessfully: true } completed)
        {
            _latest = completed.Result;
            _analysis = null;
        }

        if (_analysis is null && (_lastRead is null ||
            clock.GetElapsedTime(_lastRead.Value, context.NowTimestamp).TotalMilliseconds >= PreviewCadenceMs))
        {
            _lastRead = context.NowTimestamp;
            if (frame.CapturePreview(VisionModelPreview.MaxWidth) is { } image)
                _analysis = AnalyzeAsync(image, context.StopToken);
        }
        return _latest ?? new(frame.Info, [], []);
    }

    private void ResetPreview()
    {
        _analysis = null;
        _latest = null;
        _lastRead = _generation = null;
    }

    private async Task<FarmingTelemetry?> AnalyzeAsync(CaptureFrame image, CancellationToken stop)
    {
        try
        {
            var result = await VisionModelPreview.ReadAsync(models, modelKeys, image, stop).ConfigureAwait(false);
            return new(image.Info, result.Models, result.Boxes, image);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            Trace.TraceWarning("FarmingPreviewFailed FrameSeq={0} ErrorType={1}", image.FrameSeq, error.GetType().Name);
            return null;
        }
    }
}
