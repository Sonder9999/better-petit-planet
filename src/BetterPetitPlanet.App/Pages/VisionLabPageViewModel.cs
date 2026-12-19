using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.VisionLab;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class VisionLabPageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, VisionLabSnapshots snapshots) : ModulePageViewModel(text, lifetime, capture, host, VisionLabModule.Id)
{
    private VisionLabTelemetry? _vision;

    public string SceneText => _vision is { } telemetry
        ? Text.Get("UI.Vision.SceneFrame", ("scene", Text.Get($"UI.Scene.{telemetry.Perception.Scene.Value.State}")),
            ("frame", telemetry.Preview.FrameSeq))
        : Text.Get("UI.Vision.NoObservation");
    public string ModelText => _vision is { } telemetry ? string.Join(Text.Get("UI.ListSeparator"),
        telemetry.Models.Select(model => Text.Get("UI.Vision.Model",
            ("model", Text.Get($"UI.Vision.Model.{model.ModelKey}")), ("count", model.Total),
            ("status", Text.Get($"UI.Signal.{model.Status}"))))) : Text.Get("UI.Vision.ModelPreviewHint");
    public bool HasSnapshot => _vision is not null;

    [RelayCommand]
    private Task SaveSnapshotAsync(CancellationToken token) => RunAsync(async stop =>
    {
        if (_vision is { } preview && preview.Preview.Generation == Capture.CurrentGeneration)
        {
            await snapshots.SaveAsync(preview, stop);
            SetStatus("UI.Vision.SnapshotSaved");
        }
    }, cancellationToken: token);

    protected override void OnTelemetry(AutomationTelemetry? telemetry)
    {
        _vision = IsRunning ? telemetry as VisionLabTelemetry : null;
        NotifyObservation();
    }

    protected override (long Seq, long Generation, PreviewFrame Frame)? ReadPreview(long after)
    {
        if (_vision is { Preview: var frame } telemetry && frame.FrameSeq > after &&
            frame.Generation == Capture.CurrentGeneration)
        {
            return (frame.FrameSeq, frame.Generation, PreviewFrame.FromCapture(frame,
                telemetry.Boxes.Select(box => VisionBoxStyles.FromVisionBox(box, Text))));
        }
        return base.ReadPreview(after);
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        NotifyObservation();
    }

    private void NotifyObservation() => OnPropertiesChanged(nameof(SceneText), nameof(ModelText), nameof(HasSnapshot));
}
