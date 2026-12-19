using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Skins;
using BetterPetitPlanet.AutoInstrument.Scores;
using Vortice.Direct2D1;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

internal sealed class GPUInstrumentRenderer(TimeProvider clock) : IGPUOverlayContent
{
    private readonly object _gate = new();
    private readonly Queue<InstrumentHitEvent> _pendingHits = new();
    private readonly InstrumentEffectTimeline _effects = new();
    private PublishedFrame? _latest;
    private GPUInstrumentDrawing? _drawing;
    private Guid _renderedSession;
    private long _renderedRevision;
    private ulong _previousManual;

    public bool NeedsContinuousRender => Volatile.Read(ref _latest)?.Snapshot.IsAnimating == true || _effects.HasEffects;

    public bool Publish(InstrumentRenderSnapshot snapshot, InstrumentSkin skin, ReadOnlySpan<InstrumentHitEvent> hits)
    {
        lock (_gate)
        {
            var previous = _latest;
            bool changed = previous is null || previous.Snapshot.Session.Revision != snapshot.Session.Revision ||
                previous.Snapshot.Session.SessionId != snapshot.Session.SessionId ||
                previous.Snapshot.Session.ActiveLanes != snapshot.Session.ActiveLanes ||
                previous.Snapshot.ManualLanes != snapshot.ManualLanes ||
                previous.Snapshot.Style != snapshot.Style || !ReferenceEquals(previous.Skin, skin) || hits.Length > 0;

            foreach (var hit in hits)
            {
                if (_pendingHits.Count == 128)
                    _pendingHits.Dequeue();
                _pendingHits.Enqueue(hit);
            }

            Volatile.Write(ref _latest, new(snapshot, skin));
            return changed;
        }
    }

    public void OnDeviceCreated(ID2D1DeviceContext context) => _drawing = new(context);

    public void OnDeviceDestroyed()
    {
        _drawing?.Dispose();
        _drawing = null;
    }

    public void Render(in GPUOverlayFrame frame)
    {
        PublishedFrame? published;
        lock (_gate)
        {
            published = _latest;
            if (published is null)
                return;

            var session = published.Snapshot.Session;
            _effects.UpdateRevision(session.SessionId, session.Revision);
            while (_pendingHits.TryDequeue(out var hit))
                _effects.Add(hit);
        }

        var snapshot = published.Snapshot;
        var skin = published.Skin;
        if (_renderedSession != snapshot.Session.SessionId || _renderedRevision != snapshot.Session.Revision)
        {
            _renderedSession = snapshot.Session.SessionId;
            _renderedRevision = snapshot.Session.Revision;
            _previousManual = 0;
        }

        ulong newManual = snapshot.ManualLanes & ~_previousManual;
        for (int lane = 0; lane < 7; lane++)
            if ((newManual & (1UL << lane)) != 0)
                _effects.Add(new(_renderedSession, _renderedRevision, (InstrumentLane)lane, frame.MonotonicTimestamp,
                    InstrumentHitKind.Manual));
        _previousManual = snapshot.ManualLanes;

        _effects.Prune(frame.MonotonicTimestamp, skin.HitEffectDurationMs, clock);
        _drawing!.Draw(frame, snapshot, skin, _effects.Hits, clock);
    }

    public void Dispose()
    {
        OnDeviceDestroyed();
        lock (_gate)
        {
            _pendingHits.Clear();
            _latest = null;
        }
        _effects.Clear();
    }

    private sealed record PublishedFrame(InstrumentRenderSnapshot Snapshot, InstrumentSkin Skin);
}
