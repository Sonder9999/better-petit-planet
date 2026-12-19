using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.StaminaGuard;

/// <summary>
/// Standalone background module enabling global stamina monitoring and auto-eat
/// when the user enables Stamina Guard from Trigger Settings without running other automation modules.
/// </summary>
public sealed class StaminaGuardModule : IAutomationModule
{
    public const string Id = "stamina-guard";

    public string ModuleId => Id;
    public string LocalizationKey => "Module.StaminaGuard";
    public AutomationCapabilities RequiredCapabilities =>
        AutomationCapabilities.Capture | AutomationCapabilities.Perception | AutomationCapabilities.Input;
    public bool SupportsStaminaGuard => true;
    public int DefaultCadenceMs => 120;
    public InputPriority InputPriority => InputPriority.Background;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene;

    public bool ConfirmsSafePhase(PerceptionSnapshot snapshot) => SceneGuard.IsPlayable(snapshot);

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context) =>
        ValueTask.FromResult(new AutomationTickResult(SafeToEat: SceneGuard.IsPlayable(context.Perception)));

    public void OnRunEnded(AutomationRunId run) { }
}
