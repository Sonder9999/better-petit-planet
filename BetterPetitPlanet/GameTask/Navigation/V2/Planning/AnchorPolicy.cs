using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

[Flags]
public enum Suppression
{
    None = 0, BodyTurn = 1, CameraTransaction = 2, Tool = 4,
    SingleStep = 8, DoubleStep = 16, NarrowLanding = 32, Restore = 64
}

public sealed record AnchorPermit(long Id, FixReason Reason, bool UsesMap);

/// <summary>Single-session gate. Scheduling a fix and observing an actual map open are distinct.</summary>
public sealed class AnchorPolicy
{
    private readonly double _threshold;
    private readonly bool _usesMap;
    private readonly HashSet<CellId> _targets = [];
    private readonly HashSet<CellId> _pendingTargets = [];
    private FixReason? _pending;
    private AnchorPermit? _active;
    private long _issued;
    private bool _opened;
    public int MapOpens { get; private set; }
    public int Failures { get; private set; }
    public bool Anchored { get; private set; }
    internal double ThresholdMeters => _threshold;
    internal bool FixPending => _pending is not null;
    public double DistanceM { get; private set; }

    public AnchorPolicy(bool usesMap, double thresholdMeters = 25, bool anchored = false)
    {
        if (!double.IsFinite(thresholdMeters) || thresholdMeters <= 0)
            throw new ArgumentOutOfRangeException(nameof(thresholdMeters));
        _threshold = thresholdMeters;
        _usesMap = usesMap;
        Anchored = anchored;
    }

    public AnchorPermit? Evaluate(double traveledM, bool safeStop, Suppression suppressed = Suppression.None,
        CellId? keyTarget = null, bool confirmedFault = false, bool northAndPitchReady = true)
    {
        if (!GridEdgeBuilder.NonNegative(traveledM)) throw new ArgumentOutOfRangeException(nameof(traveledM));
        if (_active != null) throw new InvalidOperationException("Anchor permit outstanding.");
        DistanceM += traveledM;
        if (DistanceM >= _threshold) Queue(FixReason.LongDistance);
        if (keyTarget is { } target && !_targets.Contains(target))
        {
            _pendingTargets.Add(target);
            Queue(FixReason.KeyTarget);
        }
        if (confirmedFault) Queue(FixReason.Recovery);
        if (!safeStop || !northAndPitchReady || suppressed != Suppression.None) return null;
        if (Anchored && _pending == null) return null;
        _opened = false;
        return _active = new(++_issued, Anchored ? _pending!.Value : FixReason.Start, _usesMap);
    }

    // A landing queues evidence even when a narrow ledge or camera transaction still suppresses the map.
    internal void QueueLayerChange() => Queue(FixReason.Recovery);

    public void MapOpened(AnchorPermit permit)
    {
        Check(permit);
        if (!_usesMap || _opened) throw new InvalidOperationException("Map open not authorized.");
        _opened = true;
        MapOpens++;
    }

    public void Complete(AnchorPermit permit, bool accepted)
    {
        Check(permit);
        _active = null;
        if (!accepted)
        {
            Failures++;
            return;
        }
        DistanceM = 0;
        Anchored = true;
        _targets.UnionWith(_pendingTargets);
        _pendingTargets.Clear();
        _pending = null;
    }

    private void Check(AnchorPermit permit)
    {
        if (permit is null || !ReferenceEquals(_active, permit)) throw new InvalidOperationException("Expired permit.");
    }

    private void Queue(FixReason reason)
    {
        if (!_pending.HasValue || reason > _pending.Value) _pending = reason;
    }
}
