using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.VisionLab;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class VisionModelSlotViewModel(
    string modelKey,
    UILocalization text,
    YOLOModelManager models,
    IConfigService config,
    Func<bool> canEdit,
    Action<Action> tryChange) : ObservableObject
{
    public string ModelKey { get; } = modelKey;
    public string Label => text.Get($"UI.Vision.Model.{ModelKey}");
    public ObservableCollection<string> AvailableModels { get; } = [];

    public string? SelectedModel
    {
        get => models.GetActiveModelFileName(ModelKey);
        set
        {
            if (!canEdit())
                return;
            string next = string.IsNullOrWhiteSpace(value) ? string.Empty : Path.GetFileName(value.Trim());
            var available = models.GetAvailableModels(ModelKey);
            if (!string.IsNullOrEmpty(next) &&
                !available.Any(m => string.Equals(m.FileName, next, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            if (string.Equals(config.Config.GetSelectedModel(ModelKey), next, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(models.GetActiveModelFileName(ModelKey), next, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            tryChange(() => config.Update(current => current.WithSelectedModel(ModelKey, next)));
            models.SetActiveModel(ModelKey, next);
            OnPropertyChanged();
        }
    }

    public void Reload(bool forceRefresh)
    {
        var discovered = models.GetAvailableModels(ModelKey, forceRefresh);
        AvailableModels.Clear();
        foreach (var item in discovered)
            AvailableModels.Add(item.FileName);

        if (forceRefresh && canEdit())
        {
            string? active = models.GetActiveModelFileName(ModelKey);
            if (!string.IsNullOrEmpty(active) &&
                !string.Equals(config.Config.GetSelectedModel(ModelKey), active, StringComparison.OrdinalIgnoreCase))
            {
                models.SetActiveModel(ModelKey, active);
            }
        }
        OnPropertyChanged(nameof(SelectedModel));
    }

    public void RefreshLabel() => OnPropertyChanged(nameof(Label));
}

public sealed partial class VisionLabPageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, VisionLabSnapshots snapshots, YOLOModelManager models, IConfigService config)
    : ModulePageViewModel(text, lifetime, capture, host, VisionLabModule.Id)
{
    private VisionLabTelemetry? _vision;
    private bool _modelsLoaded;

    public ObservableCollection<VisionModelSlotViewModel> ModelSlots { get; } = [];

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
    private void RefreshModels() => ReloadModels(forceRefresh: true);

    [RelayCommand]
    private void OpenModelsFolder()
    {
        try
        {
            string dir = models.YOLOModelsDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("OpenModelsFolderFailed ErrorType={0}", ex.GetType().Name);
        }
    }

    [RelayCommand]
    private Task SaveSnapshotAsync(CancellationToken token) => RunAsync(async stop =>
    {
        if (_vision is { } preview && preview.Preview.Generation == Capture.CurrentGeneration)
        {
            await snapshots.SaveAsync(preview, stop);
            SetStatus("UI.Vision.SnapshotSaved");
        }
    }, cancellationToken: token);

    protected override Task OnVisitAsync(CancellationToken token)
    {
        if (!_modelsLoaded)
            ReloadModels(forceRefresh: false);
        else
            foreach (var slot in ModelSlots)
                slot.Reload(forceRefresh: false);
        return base.OnVisitAsync(token);
    }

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
        foreach (var slot in ModelSlots)
            slot.RefreshLabel();
        NotifyObservation();
    }

    private void ReloadModels(bool forceRefresh)
    {
        if (ModelSlots.Count == 0)
        {
            var keys = models.GetDiscoverableModelKeys();
            if (keys.IsDefaultOrEmpty)
                keys = [VisionModelKeys.Fishing, VisionModelKeys.Tree, VisionModelKeys.Flower];
            foreach (string key in keys)
            {
                ModelSlots.Add(new VisionModelSlotViewModel(key, Text, models, config, () => IsStopped, action => TryChange(action)));
            }
        }
        foreach (var slot in ModelSlots)
            slot.Reload(forceRefresh);
        _modelsLoaded = true;
    }

    private void NotifyObservation() => OnPropertiesChanged(nameof(SceneText), nameof(ModelText), nameof(HasSnapshot));
}
