using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.QuickCatch;

public sealed class BugCatchingModule(IConfigService config, CollectibleOCRTracker tracker, TimeProvider clock) :
    QuickCatchModule("bug-catching", "Module.BugCatching", GameTool.BugNet, HighlightPinKind.Bug, tracker, clock)
{
    protected override bool AutoSwitchTool => config.Config.BugCatching.AutoSwitchTool;
}
