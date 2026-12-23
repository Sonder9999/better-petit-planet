using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

internal sealed class EmptyCooldownTracker(double seconds, Func<long>? clockMs = null)
{
    private readonly Func<long> _clockMs = clockMs ?? (() => Environment.TickCount64);
    private readonly Dictionary<string, long> _lastEmpty = new(StringComparer.Ordinal);

    internal void RecordEmpty(string spotId) => _lastEmpty[spotId] = _clockMs();

    internal void Clear(string spotId) => _lastEmpty.Remove(spotId);

    internal bool ShouldSkip(string spotId, bool reordered) => reordered &&
        _lastEmpty.TryGetValue(spotId, out long last) && _clockMs() - last < seconds * 1000;
}
