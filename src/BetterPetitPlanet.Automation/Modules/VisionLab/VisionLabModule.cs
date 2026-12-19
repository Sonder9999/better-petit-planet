using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using BetterPetitPlanet.Automation.Modules.Farming;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;
using Microsoft.Extensions.DependencyInjection;

namespace BetterPetitPlanet.Automation.Modules.VisionLab;

public sealed record VisionLabTelemetry(CaptureFrame Preview, PerceptionSnapshot Perception,
    ImmutableArray<VisionModelCount> Models, ImmutableArray<VisionOverlayBox> Boxes) : AutomationTelemetry;

public sealed class VisionLabModule(ICaptureHub capture, YOLOModelManager models,
    [FromKeyedServices(VisionLabModule.GridMovementKey)] GridMovementController? movement = null) : IAutomationModule
{
    public const string GridMovementKey = "vision-lab";
    private static readonly ImmutableArray<string> ModelKeys = ["fishing", "tree", "flower"];
    private const PerceptionMask WorldSignals = PerceptionMask.Tool | PerceptionMask.Stamina | PerceptionMask.Sprint |
        PerceptionMask.Jump | PerceptionMask.HighlightPin | PerceptionMask.CollectiblePopup;
    private Task<VisionLabTelemetry?>? _analysis;
    private long? _generation;

    public string ModuleId => GridMovementKey;
    public string LocalizationKey => "Module.VisionLab";
    public AutomationCapabilities RequiredCapabilities => AutomationCapabilities.Capture | AutomationCapabilities.Perception |
        (movement is null ? AutomationCapabilities.None : AutomationCapabilities.Input);
    public bool SupportsStaminaGuard => false;
    public int DefaultCadenceMs => movement is null ? 150 : 25;
    public InputPriority InputPriority => InputPriority.Background;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene | PerceptionMask.ToolWheel;
    public bool ReceivesInterruptions => movement is not null;

    public PerceptionMask GetOptionalPerception(AutomationTickContext context) => context.Perception?.Scene.Value.State switch
    {
        SceneState.WorldPlayable => WorldSignals,
        SceneState.DialogueOrNewSpecies => PerceptionMask.Dialog,
        _ => PerceptionMask.None
    };

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context)
    {
        var move = movement?.Tick(context) ?? new AutomationTickResult();
        if (context.Frame is not { } frame || context.Perception is not { Status: PerceptionFrameStatus.Valid } snapshot ||
            frame.Info != snapshot.Frame)
            return ValueTask.FromResult(move);

        if (_generation != frame.Info.Generation)
        {
            _analysis = null;
            _generation = frame.Info.Generation;
        }
        VisionLabTelemetry? telemetry = null;
        if (_analysis is { IsCompletedSuccessfully: true } completed)
        {
            telemetry = completed.Result;
            _analysis = null;
        }
        if (_analysis is null && capture.CapturePreview(frame, VisionModelPreview.MaxWidth) is { } image &&
            image.Info == snapshot.Frame)
            _analysis = AnalyzeAsync(image, snapshot, context.StopToken);
        return ValueTask.FromResult(move with { Telemetry = telemetry });
    }

    public void OnRunEnded(AutomationRunId run)
    {
        movement?.Reset();
        _analysis = null;
        _generation = null;
    }

    private async Task<VisionLabTelemetry?> AnalyzeAsync(CaptureFrame image, PerceptionSnapshot snapshot, CancellationToken stop)
    {
        try
        {
            var detections = SceneGuard.IsPlayable(snapshot)
                ? await VisionModelPreview.ReadAsync(models, ModelKeys, image, stop).ConfigureAwait(false)
                : new VisionModelPreview([], []);
            var boxes = detections.Boxes.ToBuilder();
            AddPerceptionBoxes(snapshot, boxes);
            return new(image, snapshot, detections.Models, boxes.ToImmutable());
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            Trace.TraceWarning("VisionLabPreviewFailed FrameSeq={0} ErrorType={1}", image.FrameSeq, error.GetType().Name);
            return null;
        }
    }

    private static void AddPerceptionBoxes(PerceptionSnapshot snapshot, ImmutableArray<VisionOverlayBox>.Builder boxes)
    {
        if (snapshot.HighlightPin is { IsValid: true, Value.Matches.IsDefaultOrEmpty: false } pins)
            foreach (var pin in pins.Value.Matches)
                boxes.Add(new(VisionOverlayKind.HighlightPin, pin.Kind.ToString(), pin.ClientBounds, (float)pin.Confidence));

        if (snapshot.CollectiblePopup is { IsValid: true, Value.Slots.IsDefaultOrEmpty: false } popup)
            foreach (var slot in popup.Value.Slots)
                if (slot.HasPopup)
                    boxes.Add(new(VisionOverlayKind.CollectibleText, nameof(VisionOverlayKind.CollectibleText), slot.TextBounds));

        var client = snapshot.Frame.ClientScreenRect.Size;
        if (snapshot.ToolWheel is { IsValid: true, Value: { State: ToolWheelState.Open, Slots.IsDefaultOrEmpty: false } } wheel)
            foreach (var slot in wheel.Value.Slots)
                if (slot.Center.IsValid)
                    boxes.Add(new(VisionOverlayKind.WheelSlot, slot.Tool.ToString(), PointBounds(slot.Center, client, 28),
                        (float)slot.Confidence));

        if (snapshot.Dialog is { IsValid: true, Value: { Kind: DialogKind.PostCatchAnnouncement, AdvancePoint.IsValid: true } page })
            boxes.Add(new(VisionOverlayKind.DialogAdvance, page.Kind.ToString(), PointBounds(page.AdvancePoint, client, 18)));
    }

    private static RectangleF PointBounds(ClientPoint point, Size client, int radius1080p)
    {
        float radius = radius1080p * client.Height / 1080f;
        float x = (float)(point.X * (client.Width - 1));
        float y = (float)(point.Y * (client.Height - 1));
        return new(x - radius, y - radius, 2 * radius, 2 * radius);
    }
}
