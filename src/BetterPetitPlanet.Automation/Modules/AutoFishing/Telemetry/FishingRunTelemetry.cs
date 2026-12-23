using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Telemetry;

public enum FishingActivity { Walk, Step, Turn, Settle, Scan, Fish, MapFix, Recovery }
public enum TourNodeState { Pending, Current, Visited, Skipped, Blacklisted, Unreachable }

public sealed record FishingTourProgress(ImmutableArray<PatrolStop> Stops, ImmutableArray<TourNodeState> States,
    int Loop, double ElapsedSeconds, double RatePerHour, bool Running);

/// <summary>One serialized patrol owns the counters. UI readers only receive immutable snapshots.</summary>
public sealed class FishingRunTelemetry
{
    private readonly Func<double> _seconds;
    private readonly FishingRunLog _log;
    private readonly object _gate = new();
    private ImmutableArray<PatrolStop> _planned = [];
    private ImmutableArray<PatrolStop> _stops = [];
    private ImmutableArray<TourNodeState> _states = [];
    private ImmutableHashSet<int> _blacklist = [];
    private string _mode = "";
    private int _loop, _opportunities;
    private double _start, _last;
    private FishingActivity _activity;
    private FishingTotals _totals = new();
    private FishingNode? _node;
    private bool _running;
    internal Action? Updated { get; set; }

    public FishingRunTelemetry(Func<double>? seconds = null, string? dataDirectory = null, TimeProvider? clock = null)
    {
        var time = clock ?? TimeProvider.System;
        _seconds = seconds ?? (() => (double)time.GetTimestamp() / time.TimestampFrequency);
        _log = new(dataDirectory, time);
    }

    public FishingTourProgress Progress
    {
        get
        {
            lock (_gate)
            {
                double elapsed = (_running ? _seconds() : _last) - _start;
                return new(_stops, _states, _loop, elapsed, _totals.Rate(elapsed), _running);
            }
        }
    }

    internal void Prepare(string mode, ImmutableArray<PatrolStop> stops)
    {
        lock (_gate)
        {
            _blacklist = [];
            _mode = mode;
            _planned = _stops = stops;
            _states = ImmutableArray.Create(new TourNodeState[stops.Length]);
        }
        Publish();
    }

    internal IDisposable BeginLoop(int loop)
    {
        lock (_gate)
        {
            _loop = loop;
            _stops = _planned;
            _totals = new();
            _opportunities = 0;
            _states = ImmutableArray.Create(new TourNodeState[_stops.Length]);
            foreach (int index in _blacklist) _states = _states.SetItem(index, TourNodeState.Blacklisted);
            _start = _last = _seconds();
            _activity = FishingActivity.Walk;
            _running = true;
        }
        return new Scope(EndLoop);
    }

    public IDisposable? Measure(FishingActivity activity)
    {
        lock (_gate)
        {
            if (!_running || activity == FishingActivity.Walk && _activity == FishingActivity.Recovery) return null;
            Advance();
            var previous = _activity;
            _activity = activity;
            return new Scope(() =>
            {
                lock (_gate)
                {
                    if (!_running) return;
                    Advance();
                    _activity = previous;
                }
            });
        }
    }

    public void CountTurn() { lock (_gate) { if (!_running) return; _totals.Turns++; if (_node is not null) _node.Totals.Turns++; } }
    public void CountMapFix() { lock (_gate) { if (!_running) return; _totals.MapOpens++; if (_node is not null) _node.Totals.MapOpens++; } }
    public void CountRestoreView() { lock (_gate) { if (!_running) return; _totals.RestoreView++; if (_node is not null) _node.Totals.RestoreView++; } }

    internal void BeginNode(int index, PatrolStop stop, string kind, string? spotId = null)
    {
        lock (_gate)
        {
            Advance();
            FlushNode();
            _node = new(index + 1, stop, kind) { SpotId = spotId };
            if ((uint)index < (uint)_states.Length)
                _states = _states.SetItem(index, TourNodeState.Current);
        }
        Publish();
    }

    internal void BeginOpportunity(PatrolStop stop)
    {
        lock (_gate)
        {
            Advance();
            FlushNode();
            _node = new(++_opportunities + _stops.Length, stop, "Opportunity");
        }
    }

    internal void RecordArrival(Arrival arrival)
    {
        lock (_gate)
        {
            if (_node is not null) _node.Arrival = arrival;
        }
    }

    internal void CompleteNode(FishingStopOutcome outcome, int caught)
    {
        lock (_gate)
        {
            Advance();
            if (_node is null) return;
            _node.Result = outcome.ToString();
            _node.Totals.Record(outcome, caught);
            _totals.Record(outcome, caught);
            int idx = _node.Id - 1;
            if ((uint)idx < (uint)_states.Length && _states[idx] == TourNodeState.Current)
                _states = _states.SetItem(idx, TourNodeState.Visited);
        }
        Publish();
    }

    internal void Blacklist(int index)
    {
        lock (_gate)
        {
            _blacklist = _blacklist.Add(index);
            if ((uint)index < (uint)_states.Length)
                _states = _states.SetItem(index, TourNodeState.Blacklisted);
            if (_node?.Id == index + 1)
            {
                if (_node.Arrival is null)
                {
                    _node.Totals.Skipped++;
                    _totals.Skipped++;
                }
                _node.Result = nameof(TourNodeState.Blacklisted);
            }
        }
        Publish();
    }

    internal void Skip(bool unreachable)
    {
        lock (_gate)
        {
            if (_node is null) return;
            var state = unreachable ? TourNodeState.Unreachable : TourNodeState.Skipped;
            int idx = _node.Id - 1;
            if ((uint)idx < (uint)_states.Length)
                _states = _states.SetItem(idx, state);
            _node.Result = state.ToString();
            _node.Totals.Skipped++;
            _totals.Skipped++;
        }
        Publish();
    }

    private void Advance()
    {
        double now = _seconds();
        double delta = now - _last;
        _totals.Seconds[(int)_activity] += delta;
        if (_node is not null) _node.Totals.Seconds[(int)_activity] += delta;
        _last = now;
    }

    private void FlushNode()
    {
        if (_node is null) return;
        _log.Node(_mode, _loop, _node);
        _node = null;
    }

    private void EndLoop()
    {
        lock (_gate)
        {
            Advance();
            _running = false;
            int active = _states.IndexOf(TourNodeState.Current);
            if (active >= 0)
                _states = _states.SetItem(active, TourNodeState.Pending);
            FlushNode();
        }
        _log.Loop(_mode, _loop, _stops.Length + _opportunities, _totals, _last - _start);
        Publish();
    }

    private void Publish()
    {
        try { Updated?.Invoke(); }
        catch (Exception ex) { Trace.TraceWarning("FishingTelemetryPublishFailed Error={0}", ex.Message); }
    }

    private sealed class Scope(Action close) : IDisposable
    {
        private Action? _close = close;
        public void Dispose() => Interlocked.Exchange(ref _close, null)?.Invoke();
    }
}

internal sealed class FishingNode(int id, PatrolStop stop, string kind)
{
    public string? SpotId { get; init; }
    public int Id => id;
    public PatrolStop Stop => stop;
    public string Kind => kind;
    public string Result { get; set; } = "Interrupted";
    public Arrival? Arrival { get; set; }
    public FishingTotals Totals { get; } = new();
}

internal sealed class FishingTotals
{
    public readonly double[] Seconds = new double[Enum.GetValues<FishingActivity>().Length];
    public int Turns, MapOpens, RestoreView, Visited, Skipped, Caught, NoFish, Rejected;
    public double Rate(double elapsed) => elapsed > 0 ? Caught * 3600.0 / elapsed : 0;

    public void Record(FishingStopOutcome result, int caught)
    {
        Visited++;
        switch (result)
        {
            case FishingStopOutcome.Caught: Caught += Math.Max(1, caught); break;
            case FishingStopOutcome.NoFish: NoFish++; break;
            case FishingStopOutcome.CastEntryRejected:
            case FishingStopOutcome.AimFailed: Rejected++; break;
            default: Caught += caught; break;
        }
    }
}
