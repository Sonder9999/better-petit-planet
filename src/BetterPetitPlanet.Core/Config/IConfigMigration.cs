using System.Text.Json;
using System.Text.Json.Nodes;

namespace BetterPetitPlanet.Core.Config;

public interface IConfigMigration
{
    int FromVersion { get; }

    /// <summary>Updates the raw JSON from FromVersion to FromVersion + 1 before model defaults are applied.</summary>
    void Migrate(JsonObject config);
}

internal sealed class LegacyStaminaMigration : IConfigMigration
{
    public int FromVersion => 0;

    public void Migrate(JsonObject config)
    {
        const string delay = nameof(StaminaConfig.AutoEatDelayMs);
        if (config[nameof(AppConfig.General)] is not JsonObject general ||
            !general.TryGetPropertyValue(delay, out var legacyDelay))
        {
            return;
        }

        var stamina = config[nameof(AppConfig.Stamina)] switch
        {
            JsonObject section => section,
            null => new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true }),
            _ => throw new JsonException("Stamina settings must be a JSON object.")
        };
        if (!stamina.ContainsKey(delay) && legacyDelay is not null)
        {
            stamina[delay] = legacyDelay.DeepClone();
        }
        if (stamina.Parent is null)
        {
            config[nameof(AppConfig.Stamina)] = stamina;
        }
        general.Remove(delay);
    }
}

internal sealed class LegacyClientProfileMigration : IConfigMigration
{
    public int FromVersion => 1;

    public void Migrate(JsonObject config)
    {
        if (config[nameof(AppConfig.General)] is not JsonObject general || config[nameof(AppConfig.ClientProfiles)] is not null)
        {
            return;
        }

        string? process = general["ProcessName"]?.GetValue<string>().Trim();
        string? title = general["WindowTitle"]?.GetValue<string>().Trim();
        general.Remove("ProcessName");
        general.Remove("WindowTitle");

        var profile = new JsonObject();
        if (!string.IsNullOrEmpty(process) && !string.Equals(process, GameClientProfiles.DefaultProcessName, StringComparison.OrdinalIgnoreCase))
        {
            profile[nameof(GameClientProfile.ProcessNamePatterns)] = new JsonArray(JsonValue.Create(process));
        }

        var region = string.Equals(title, GameClientProfiles.GlobalTitle, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(title, GameClientProfiles.GlobalCompactTitle, StringComparison.OrdinalIgnoreCase)
            ? GameClientRegion.Global : GameClientRegion.CN;
        if (!string.IsNullOrEmpty(title) && region != GameClientRegion.Global && title != GameClientProfiles.CnTitle)
        {
            profile[nameof(GameClientProfile.WindowTitlePatterns)] = new JsonArray(JsonValue.Create(title));
        }

        string regionKey = nameof(AppConfig.ActiveClientRegion);
        config[regionKey] ??= region.ToString();
        if (profile.Count > 0)
        {
            // An explicit empty array preserves an absent legacy filter through profile defaulting.
            if (string.IsNullOrEmpty(process))
            {
                profile[nameof(GameClientProfile.ProcessNamePatterns)] = new JsonArray();
            }
            if (string.IsNullOrEmpty(title))
            {
                profile[nameof(GameClientProfile.WindowTitlePatterns)] = new JsonArray();
            }

            string selectedRegion = config[regionKey]!.GetValue<string>();
            config[nameof(AppConfig.ClientProfiles)] = new JsonObject { [selectedRegion] = profile };
        }
    }
}

internal sealed class AutoInstrumentMigration : IConfigMigration
{
    public int FromVersion => 2;

    public void Migrate(JsonObject config)
    {
        Rename(config, "Music", nameof(AppConfig.AutoInstrument));
        if (config[nameof(AppConfig.Hotkey)] is JsonObject hotkeys)
            Rename(hotkeys, "ToggleMusicHotkey", LegacyHotkeyMigration.AutoInstrumentField);
    }

    private static void Rename(JsonObject section, string oldName, string newName)
    {
        if (section.Remove(oldName, out var existing) && !section.ContainsKey(newName))
            section[newName] = existing;
    }
}

internal sealed class LegacyHotkeyMigration : IConfigMigration
{
    internal const string AutoInstrumentField = "ToggleAutoInstrumentHotkey";
    private static readonly JsonSerializerOptions BindingOptions = new() { PropertyNameCaseInsensitive = true };

    public int FromVersion => 3;

    public void Migrate(JsonObject config)
    {
        if (config[nameof(AppConfig.Hotkey)] is not JsonObject hotkeys)
            return;

        hotkeys.Remove("ToggleAutoPickHotkey", out var autoPick);
        hotkeys.Remove(AutoInstrumentField, out var autoInstrument);
        if (autoPick is null && autoInstrument is null)
            return;

        const string bindingsKey = nameof(HotkeyConfig.ModuleBindings);
        var bindings = hotkeys[bindingsKey]?.Deserialize<Dictionary<string, HotkeyChord?>>(BindingOptions)
            ?? new Dictionary<string, HotkeyChord?>(StringComparer.Ordinal);
        var used = bindings.Values.OfType<HotkeyChord>().ToHashSet();
        int originalCount = bindings.Count;

        // Keep canonical choices, including explicit clears. AutoPick historically won duplicate legacy chords.
        AddLegacyBinding("auto-pick", autoPick);
        AddLegacyBinding("auto-instrument", autoInstrument);
        if (bindings.Count != originalCount)
            hotkeys[bindingsKey] = JsonSerializer.SerializeToNode(bindings);

        void AddLegacyBinding(string id, JsonNode? legacy)
        {
            if (ParseLegacyChord(legacy) is { } chord && chord.Key != HotkeyConfig.EmergencyStopKey && used.Add(chord))
                bindings.TryAdd(id, chord);
        }
    }

    private static HotkeyChord? ParseLegacyChord(JsonNode? legacy)
    {
        if (legacy is not JsonValue node || !node.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value))
            return null;

        string[] parts = value.ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries);
        HotkeyModifiers modifiers = HotkeyModifiers.None;
        foreach (string part in parts.SkipLast(1))
        {
            var modifier = part switch
            {
                "CTRL" or "CONTROL" => HotkeyModifiers.Ctrl,
                "ALT" => HotkeyModifiers.Alt,
                "SHIFT" => HotkeyModifiers.Shift,
                "WIN" or "WINDOWS" => HotkeyModifiers.Windows,
                _ => HotkeyModifiers.None
            };
            if (modifier == HotkeyModifiers.None)
                return null;
            modifiers |= modifier;
        }

        string key = parts[^1];
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
            return new(key[0], modifiers);
        return key.StartsWith('F') && ushort.TryParse(key.AsSpan(1), out ushort function) && function is >= 1 and <= 24
            ? new((ushort)(0x6F + function), modifiers) : null;
    }
}

internal sealed class BlueprintGuideMigration : IConfigMigration
{
    public int FromVersion => 4;

    public void Migrate(JsonObject config)
    {
        if (config[nameof(AppConfig.General)] is JsonObject general)
        {
            general[nameof(GeneralConfig.BlueprintGuideDisclaimerAccepted)] ??= false;
            general[nameof(GeneralConfig.EnableBlueprintGuide)] ??= true;
        }
    }
}
