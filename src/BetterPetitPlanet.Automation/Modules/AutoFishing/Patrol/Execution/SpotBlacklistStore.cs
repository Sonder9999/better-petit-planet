using System;
using System.Collections.Generic;
using System.IO;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

internal sealed record BlacklistedSpot(string SpotId, string Reason, int Count, DateTimeOffset LastTime);

internal sealed class SpotBlacklistStore(string? path = null)
{
    private readonly MapDataFile<Dictionary<string, BlacklistedSpot>> _file = new(path ??
        Path.Combine(new BetterPetitPlanet.Core.AppPathResolver().DataDirectory, "navigation", "fishing_spot_blacklist.json"));

    internal IReadOnlyDictionary<string, BlacklistedSpot> Load(MapKey key) => _file.Load(key) ?? [];

    internal void Record(MapKey key, string spotId, string reason, int count) => _file.Update(key, entries =>
    {
        entries ??= [];
        entries[spotId] = new(spotId, reason, count, DateTimeOffset.UtcNow);
        return entries;
    });
}
