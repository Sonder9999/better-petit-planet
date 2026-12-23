using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Perception;

internal interface IPerceptionDetectors
{
    PerceptionProfile GetProfile();
    Signal<SceneObservation> DetectScene(DetectorFrame frame, ToolWheelObservation wheel);
    Signal<CurrentToolObservation> DetectTool(DetectorFrame frame);
    Signal<CurrentToolObservation> DetectToolPrompt(DetectorFrame frame) => DetectTool(frame);
    Signal<ToolWheelObservation> DetectToolWheel(DetectorFrame frame);
    Signal<StaminaWarningObservation> DetectStamina(DetectorFrame frame);
    Signal<SprintObservation> DetectSprint(DetectorFrame frame);
    Signal<JumpPromptObservation> DetectJump(DetectorFrame frame);
    Func<Signal<HighlightPinObservation>>? PrepareHighlightPin(DetectorFrame frame);
    Func<Signal<CollectiblePopupObservation>>? PrepareCollectiblePopup(DetectorFrame frame);
    Func<Signal<DialogObservation>>? PrepareDialog(DetectorFrame frame, SceneObservation scene);
}

internal sealed class PerceptionDetectors : IPerceptionDetectors
{
    private readonly IConfigService _config;
    private readonly AppPathResolver _paths;
    private readonly VisionOverrides _overrides;
    private readonly DialogDetector _dialog;
    private (VisionThresholds Revision, VisionTemplateCatalog Catalog) _templates;

    public PerceptionDetectors(IConfigService config, AppPathResolver paths, VisionOverrides overrides, IOCREngine ocr)
    {
        _config = config;
        _paths = paths;
        _overrides = overrides;
        _templates = (overrides.Current, new VisionTemplateCatalog(paths));
        _templates.Catalog.Prepare(config.Config.GetActiveClientProfile().ClientLocale ?? "common").GetAwaiter().GetResult();
        _dialog = new(new(paths), ocr);
    }

    public PerceptionProfile GetProfile()
    {
        var config = _config.Config;
        string locale = config.GetActiveClientProfile().ClientLocale ?? "common";
        var revision = _overrides.Current;
        if (revision != _templates.Revision)
            _templates = (revision, new VisionTemplateCatalog(_paths));
        var load = _templates.Catalog.Prepare(locale);
        return new(locale, config.General.DirectMLDeviceId, revision)
        {
            Templates = load.IsCompletedSuccessfully ? load.Result : null
        };
    }

    public Signal<SceneObservation> DetectScene(DetectorFrame frame, ToolWheelObservation wheel) => SceneStateDetector.Detect(frame, wheel);
    public Signal<CurrentToolObservation> DetectTool(DetectorFrame frame) => CurrentToolDetector.Detect(frame);
    public Signal<CurrentToolObservation> DetectToolPrompt(DetectorFrame frame) => CurrentToolDetector.Detect(frame, promptOnly: true);
    public Signal<ToolWheelObservation> DetectToolWheel(DetectorFrame frame) => ToolWheelDetector.Detect(frame);
    public Signal<StaminaWarningObservation> DetectStamina(DetectorFrame frame) => StaminaWarningDetector.Detect(frame);
    public Signal<SprintObservation> DetectSprint(DetectorFrame frame) => SprintDetector.Detect(frame);
    public Signal<JumpPromptObservation> DetectJump(DetectorFrame frame) => JumpPromptDetector.Detect(frame);
    public Func<Signal<HighlightPinObservation>>? PrepareHighlightPin(DetectorFrame frame) => HighlightPinDetector.Prepare(frame);
    public Func<Signal<CollectiblePopupObservation>>? PrepareCollectiblePopup(DetectorFrame frame) => CollectiblePopupDetector.Prepare(frame);
    public Func<Signal<DialogObservation>>? PrepareDialog(DetectorFrame frame, SceneObservation scene) => _dialog.Prepare(frame, scene);
}
