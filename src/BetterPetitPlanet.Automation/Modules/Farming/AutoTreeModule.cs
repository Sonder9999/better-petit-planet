using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.Farming;

public sealed class AutoTreeModule(YOLOModelManager models, TimeProvider clock) :
    FarmingPreviewModule("auto-tree", "Module.AutoTree", ["tree"], models, clock);
