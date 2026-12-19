using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.StaminaGuard;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.App.Infrastructure;

public sealed class ShellAutomation(IAutomationHost host, IConfigService config)
{
    public bool SetRunning(string id, bool running)
    {
        if (id == StaminaGuardModule.Id)
        {
            if (config.Config.Stamina.AutoEatEnabled != running)
                config.Update(current => current with { Stamina = current.Stamina with { AutoEatEnabled = running } });
            return running ? host.StartModule(id) : host.StopModule(id);
        }

        if (!running)
            return host.StopModule(id);

        // These configuration switches are also checked by the modules on every tick.
        var settings = config.Config;
        if (id == "auto-pick" && !settings.AutoPick.Enabled)
            config.Update(current => current with { AutoPick = current.AutoPick with { Enabled = true } });
        else if (id == "auto-dialogue" && !settings.AutoDialogue.Enabled)
            config.Update(current => current with { AutoDialogue = current.AutoDialogue with { Enabled = true } });

        return host.StartModule(id);
    }

    public void Toggle(string id) =>
        SetRunning(id, !host.GetStatuses().Any(status => status.ModuleId == id && status.IsActive));

    public string DescribeStamina(UILocalization text)
    {
        if (!config.Config.Stamina.AutoEatEnabled)
            return text.Get("UI.Stamina.Disabled");
        var stamina = host.GetStatuses().Where(status => status.IsActive)
            .Select(status => status.Parameters.Stamina).FirstOrDefault(value => value is { BlocksNewWork: true });
        return stamina is { } active
            ? text.Get($"UI.Stamina.{active.State}", ("seconds", (int)Math.Ceiling(active.Remaining.TotalSeconds)))
            : text.Get("UI.Stamina.Idle");
    }
}
