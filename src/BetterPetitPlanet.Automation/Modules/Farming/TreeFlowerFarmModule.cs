using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.Farming;

public sealed class TreeFlowerFarmModule(YOLOModelManager models, GridMovementController movement, TimeProvider clock) :
    FarmingPreviewModule("tree-flower-farm", "Module.TreeFlowerFarm", ["tree", "flower"], models, clock)
{
    public override AutomationCapabilities RequiredCapabilities => base.RequiredCapabilities | AutomationCapabilities.Input;
    public override bool ReceivesInterruptions => true;
    public override int DefaultCadenceMs => 25;
    public override InputPriority InputPriority => InputPriority.NormalAction;

    public override ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context) =>
        ValueTask.FromResult(movement.Tick(context) with { Telemetry = ReadPreview(context) });

    public override void OnRunEnded(AutomationRunId run)
    {
        movement.Reset();
        base.OnRunEnded(run);
    }
}
