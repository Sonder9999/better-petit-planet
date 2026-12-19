using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.Farming;

public sealed class AutoFlowerModule(YOLOModelManager models, TimeProvider clock) :
    FarmingPreviewModule("auto-flower", "Module.AutoFlower", ["flower"], models, clock);
