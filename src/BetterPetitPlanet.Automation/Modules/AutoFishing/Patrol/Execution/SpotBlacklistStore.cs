using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

internal sealed record BlacklistedSpot(string SpotId, string Reason, int Count, DateTimeOffset LastTime);

internal sealed class SpotBlacklistStore
{
    private readonly MapDataFile<Dictionary<string, BlacklistedSpot>> _file;
    private readonly TimeProvider _clock;

    internal SpotBlacklistStore(string? path = null, TimeProvider? clock = null)
        : this(path is not null ? path : Path.Combine(new AppPathResolver().DataDirectory, "navigation", "fishing_spot_blacklist.json"),
            clock, resolvedPath: true)
    {
    }

    internal SpotBlacklistStore(AppPathResolver paths, TimeProvider? clock = null)
        : this(paths.DataPath(Path.Combine("navigation", "fishing_spot_blacklist.json")), clock, resolvedPath: true)
    {
    }

    private SpotBlacklistStore(string path, TimeProvider? clock, bool resolvedPath)
    {
        _ = resolvedPath;
        _file = new(path);
        _clock = clock ?? TimeProvider.System;
    }

    internal IReadOnlyDictionary<string, BlacklistedSpot> Load(MapKey key) => _file.Load(key) ?? [];

    internal void Record(MapKey key, string spotId, string reason, int count) => _file.Update(key, entries =>
    {
        entries ??= [];
        entries[spotId] = new(spotId, reason, count, _clock.GetUtcNow());
        return entries;
    });
}
