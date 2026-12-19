namespace BetterPetitPlanet.AutoInstrument.Rendering;

/// <summary>Hit instances use monotonic host time so effects fade even with a paused chart.</summary>
public sealed class InstrumentEffectTimeline
{
    private readonly List<InstrumentHitEvent> _hits = [];
    private Guid _sessionId;
    private long _revision;

    public IReadOnlyList<InstrumentHitEvent> Hits => _hits;
    public bool HasEffects => _hits.Count != 0;

    public void UpdateRevision(Guid sessionId, long revision)
    {
        if (sessionId != _sessionId || revision != _revision)
        {
            _hits.Clear();
            _sessionId = sessionId;
            _revision = revision;
        }
    }

    public void Add(InstrumentHitEvent hit)
    {
        if (hit.SessionId == _sessionId && hit.Revision == _revision)
        {
            if (_hits.Count == 128)
                _hits.RemoveAt(0);
            _hits.Add(hit);
        }
    }

    public void Prune(long timestamp, double durationMs, TimeProvider clock) =>
        _hits.RemoveAll(hit => clock.GetElapsedTime(hit.Timestamp, timestamp).TotalMilliseconds >= durationMs);

    public void Clear() => _hits.Clear();
}
