using System;
using System.Collections.Generic;
using System.IO;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing.Execution;

internal sealed record BlacklistedSpot(string SpotId, string Reason, int Count, DateTimeOffset LastTime);

internal sealed class SpotBlacklistStore(string? path = null)
{
    private readonly MapDataFile<Dictionary<string, BlacklistedSpot>> _file = new(path ??
        Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "fishing_spot_blacklist.json"));

    internal IReadOnlyDictionary<string, BlacklistedSpot> Load(MapKey key) => _file.Load(key) ?? [];

    internal void Record(MapKey key, string spotId, string reason, int count) => _file.Update(key, entries =>
    {
        entries ??= [];
        entries[spotId] = new(spotId, reason, count, DateTimeOffset.UtcNow);
        return entries;
    });
}
