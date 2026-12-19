using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.QuickCatch;

public sealed class BeachcombingModule(IConfigService config, CollectibleOCRTracker tracker, TimeProvider clock) :
    QuickCatchModule("beachcombing", "Module.Beachcombing", GameTool.BeachClamp, HighlightPinKind.BeachCreature, tracker, clock)
{
    protected override bool AutoSwitchTool => config.Config.Beachcombing.AutoSwitchTool;
}
