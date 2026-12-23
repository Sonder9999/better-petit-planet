using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

internal sealed class FishingWatchdog(FishingTourConfig settings, MapKey map, SpotBlacklistStore? store = null,
    Func<MapKey?>? currentMap = null, Func<CancellationToken, Task<bool>>? locate = null,
    Func<CancellationToken, Task<bool>>? unstuck = null, TimeProvider? timeProvider = null,
    Func<bool, CancellationToken, Task<bool>>? unstuckWithPreference = null,
    Func<bool>? isPaused = null)
{
    internal const string IslandChanged = "IslandChanged:岛屿已改动，请重新读取缓存或扫描";
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(settings.NoProgressSec);
    private readonly Dictionary<string, int> _failures = [];
    private readonly HashSet<string> _blacklisted = [];
    private readonly Dictionary<CellId, int> _noPaths = [];
    private CancellationTokenSource? _deadline;
    private int _stage, _skips;
    private bool _retryAfterSkips;
    private CellId? _stuckAnchor;
    private int _stuckRecoveries;
    internal string? Failure { get; private set; }
    internal bool FixRequired { get; private set; }
    internal int StuckRecoveries => _stuckRecoveries;
    internal bool IsBlacklisted(string id) => _blacklisted.Contains(id);
    internal bool HasUnstuck => unstuckWithPreference is not null || unstuck is not null;

    internal bool CheckMap()
    {
        if (currentMap is not null && currentMap() != map) Failure = IslandChanged;
        return Failure is null;
    }

    internal void Progress()
    {
        if (_deadline?.IsCancellationRequested == true) return;
        if (!CheckMap())
        {
            _deadline?.Cancel();
            return;
        }
        _stage = 0;
        _deadline?.CancelAfter(_timeout);
    }

    internal void RequestFix() => FixRequired = true;

    internal bool Observe(string id, FishingStopOutcome result, string? reason = null)
    {
        if (!CheckMap()) return false;
        if (result == FishingStopOutcome.CastEntryRejected) RequestFix();
        if (result is not (FishingStopOutcome.CastEntryRejected or FishingStopOutcome.AimFailed) || IsBlacklisted(id)) return false;
        int count = _failures[id] = _failures.GetValueOrDefault(id) + 1;
        string code = reason is not (null or "None") ? reason : result.ToString();
        System.Diagnostics.Trace.TraceInformation("SpotTour spot={0} result={1} reason={2} failures={3}", id, result, code, count);
        if (count < settings.Watchdog.SpotFailureLimit) return false;
        _blacklisted.Add(id);
        store?.Record(map, id, code, count);
        System.Diagnostics.Trace.TraceWarning("SpotTour blacklisted {0} reason={1} failures={2}", id, code, count);
        return true;
    }

    internal void Visited()
    {
        _skips = 0;
        _retryAfterSkips = false;
        ClearStuck();
    }

    internal bool RecordRecovery(CellId cell)
    {
        int limit = Math.Max(1, settings.Watchdog.StuckRecoveryLimit);
        double radius = Math.Max(1.0, settings.Watchdog.StuckRadiusCells);
        if (_stuckAnchor is { } anchor && anchor.Layer == cell.Layer &&
            FishingSpot.Distance(anchor, cell) <= radius)
        {
            _stuckRecoveries++;
        }
        else
        {
            _stuckAnchor = cell;
            _stuckRecoveries = 1;
        }
        if (_stuckRecoveries >= 2)
        {
            System.Diagnostics.Trace.TraceWarning("SpotTour same-area recovery count={0}/{1} at {2} anchor={3}",
                _stuckRecoveries, limit, cell, _stuckAnchor);
        }
        return _stuckRecoveries >= limit;
    }

    internal void ClearStuck()
    {
        _stuckAnchor = null;
        _stuckRecoveries = 0;
    }

    internal async Task<bool> TryRescueStuckAsync(bool preferEntrance, string reason, CancellationToken ct)
    {
        if (!CheckMap() || !HasUnstuck) return false;
        Func<CancellationToken, Task<bool>> action = unstuckWithPreference is not null
            ? token => unstuckWithPreference(preferEntrance, token)
            : unstuck!;
        bool ok = await TryAsync(action, reason, ct).ConfigureAwait(false);
        if (ok)
        {
            ClearStuck();
            FixRequired = false;
            Progress();
        }
        return ok;
    }

    internal void Skipped(CellId cell, string reason)
    {
        if (reason == "NoPath") NoPath(cell);
        if (_retryAfterSkips) Failure ??= "ConsecutiveSkips";
        else if (++_skips >= settings.Watchdog.ConsecutiveSkipLimit) RequestFix();
    }

    internal void NoPath(CellId cell)
    {
        _noPaths[cell] = _noPaths.GetValueOrDefault(cell) + 1;
        int nearby = _noPaths.Where(pair => pair.Key.Layer == cell.Layer &&
            FishingSpot.Distance(cell, pair.Key) <= settings.Watchdog.NoPathRadiusCells).Sum(pair => pair.Value);
        if (nearby >= settings.Watchdog.RegionalNoPathLimit) Failure = IslandChanged;
    }

    internal async Task<bool> BeforeReplanAsync(double drift, CancellationToken ct)
    {
        if (!CheckMap()) return false;
        if (!FixRequired && drift <= settings.ReplanDriftCells) return true;
        FixRequired = false;
        bool fixedPose = await TryAsync(locate, "Evidence", ct).ConfigureAwait(false);
        if (_skips >= settings.Watchdog.ConsecutiveSkipLimit) _retryAfterSkips = true;
        if (!fixedPose) Failure = _retryAfterSkips ? "ConsecutiveSkips" : "EvidenceFixFailed";
        return fixedPose && CheckMap();
    }

    // A deadline cancels only the active batch. Await lease cleanup before any recovery input.
    internal async Task GuardAsync(Func<CancellationToken, Task> travel, Action<CancellationToken> replan,
        CancellationToken ct)
    {
        while (CheckMap())
        {
            ct.ThrowIfCancellationRequested();
            using var deadline = new CancellationTokenSource(_timeout, timeProvider ?? TimeProvider.System);
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            _deadline = deadline;
            try
            {
                await travel(batch.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                if (Failure is not null) return;
                if (isPaused?.Invoke() == true)
                {
                    System.Diagnostics.Trace.TraceInformation("SpotTour paused for focus loss; deferring NoProgress watchdog until game foreground returns.");
                    while (isPaused())
                        await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
                System.Diagnostics.Trace.TraceWarning("SpotTour no progress for {Seconds}s, recovery stage {Stage}", _timeout.TotalSeconds, _stage);
            }
            finally { _deadline = null; }
            ct.ThrowIfCancellationRequested();
            if (!CheckMap()) return;
            bool recovered = false;
            if (_stage == 0)
            {
                _stage = 1;
                recovered = await TryAsync(locate, "NoProgress", ct).ConfigureAwait(false);
            }
            if (!recovered && _stage == 1 && CheckMap())
            {
                _stage = 2;
                Func<CancellationToken, Task<bool>>? rescue = unstuckWithPreference is not null
                    ? token => unstuckWithPreference(false, token)
                    : unstuck;
                recovered = await TryAsync(rescue, "NorthOnly", ct).ConfigureAwait(false);
            }
            if (!recovered) { Failure ??= "NoProgress"; return; }
            FixRequired = false;
            replan(ct);
            while (FixRequired && CheckMap())
            {
                if (!await BeforeReplanAsync(0, ct).ConfigureAwait(false)) return;
                replan(ct);
            }
        }
    }

    private async Task<bool> TryAsync(Func<CancellationToken, Task<bool>>? action, string reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (action is null) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_timeout);
        try
        {
            bool ok = await action(budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return ok;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (ex is InvalidOperationException or TimeoutException || ex is OperationCanceledException && budget.IsCancellationRequested))
        {
            System.Diagnostics.Trace.TraceWarning("SpotTour recovery failed reason={0} error={1}", reason, ex.Message);
            return false;
        }
    }
}
