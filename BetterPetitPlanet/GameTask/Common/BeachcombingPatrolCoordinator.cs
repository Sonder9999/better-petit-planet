using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common;

public enum BeachcombingPatrolMode
{
    ManualQuickCatch,
    CoastalLoop
}

/// <summary>
/// Canonical patrol route labels and parsers for BeachcombingPage and BeachcombingConfig.
/// Accepts legacy Phase-1 labels for seamless config migration.
/// </summary>
public static class BeachcombingPatrolRoutes
{
    public const string ManualRouteLabel = "手动跑图 + 高亮标瞬发";
    public const string CoastalLoopRouteLabel = "全海滩循环巡逻";

    public static IReadOnlyList<string> AllLabels { get; } = [ManualRouteLabel, CoastalLoopRouteLabel];

    public static BeachcombingPatrolMode ParseMode(string? label)
    {
        if (!string.IsNullOrWhiteSpace(label) &&
            (label.Contains("循环巡逻", StringComparison.Ordinal) ||
             label.Contains("Coastal", StringComparison.OrdinalIgnoreCase)))
        {
            return BeachcombingPatrolMode.CoastalLoop;
        }
        return BeachcombingPatrolMode.ManualQuickCatch;
    }

    public static string NormalizeLabel(string? label) =>
        ParseMode(label) == BeachcombingPatrolMode.CoastalLoop
            ? CoastalLoopRouteLabel
            : ManualRouteLabel;
}

/// <summary>
/// Thread-safe 3-state cooperation gate between continuous coastal beach walking and real-time
/// highlight-pin catching / stamina eating / tool switching:
/// - NavNonWalk (pitch lock, M-map open/close, jump): suppresses world click/eat/switch triggers.
/// - CatchAction (left-click harvest, tool wheel, stamina Z): immediately yields walking (<= 8 ms)
///   and holds navigation until the action + animation settle window completes.
/// </summary>
public sealed class PatrolActionCooperationGate
{
    private readonly object _gate = new();
    private bool _navNonWalkActive;
    private bool _catchActionActive;
    private long _catchHoldUntilTickMs;

    public bool IsNavNonWalkActive
    {
        get { lock (_gate) return _navNonWalkActive; }
    }

    public bool ShouldYieldWalk
    {
        get
        {
            lock (_gate)
            {
                return _catchActionActive || Environment.TickCount64 < _catchHoldUntilTickMs;
            }
        }
    }

    public bool TryEnterCatchAction()
    {
        lock (_gate)
        {
            if (_navNonWalkActive)
                return false;
            _catchActionActive = true;
            return true;
        }
    }

    public void ExitCatchAction(int holdAfterMs = 0)
    {
        lock (_gate)
        {
            _catchActionActive = false;
            if (holdAfterMs > 0)
            {
                long target = Environment.TickCount64 + holdAfterMs;
                if (target > _catchHoldUntilTickMs)
                    _catchHoldUntilTickMs = target;
            }
        }
    }

    public async Task WaitUntilCatchIdleAsync(CancellationToken ct)
    {
        while (ShouldYieldWalk)
        {
            ct.ThrowIfCancellationRequested();
            if (AutomationFrameHelper.IsF12Pressed())
                throw new OperationCanceledException("F12", ct);
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    public async Task EnterNavNonWalkAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (AutomationFrameHelper.IsF12Pressed())
                throw new OperationCanceledException("F12", ct);
            lock (_gate)
            {
                if (!_catchActionActive && Environment.TickCount64 >= _catchHoldUntilTickMs)
                {
                    _navNonWalkActive = true;
                    return;
                }
            }
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    public void ExitNavNonWalk()
    {
        lock (_gate)
        {
            _navNonWalkActive = false;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _navNonWalkActive = false;
            _catchActionActive = false;
            _catchHoldUntilTickMs = 0;
        }
    }
}

/// <summary>
/// Orchestrates repeating full-beach coastal patrol for BeachcombingService using the
/// business-agnostic IUniversalPatrolSession, with cooperative mid-walk harvest pauses and
/// guaranteed WorldPlayable + OWNED_KEYS=0 restoration.
/// </summary>
public sealed class BeachcombingPatrolCoordinator
{
    private readonly IUniversalPatrolSession _session;
    private readonly PatrolActionCooperationGate _cooperationGate;
    private readonly ILogger? _logger;
    private readonly int _stopDwellMs;

    public BeachcombingPatrolCoordinator(
        IUniversalPatrolSession session,
        PatrolActionCooperationGate cooperationGate,
        ILogger? logger = null,
        int stopDwellMs = 350)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _cooperationGate = cooperationGate ?? throw new ArgumentNullException(nameof(cooperationGate));
        _logger = logger;
        _stopDwellMs = Math.Clamp(stopDwellMs, 0, 5000);
    }

    public async Task RunAsync(
        CancellationToken ct,
        bool repeat = true,
        int maxStopsPerLap = 0,
        Action<string>? onStatus = null)
    {
        int lap = 0;
        try
        {
            do
            {
                ct.ThrowIfCancellationRequested();
                lap++;
                onStatus?.Invoke($"全海滩巡逻 第 {lap} 圈规划中...");
                var options = new CoastalPatrolExecutionOptions
                {
                    TotalLoopStops = 28,
                    MaxStopsToVisit = maxStopsPerLap,
                    RequireStopFacing = false,
                    VerifyDryBankOnArrival = false,
                    StopDwellMs = _stopDwellMs,
                    ShouldYieldMove = () => _cooperationGate.ShouldYieldWalk,
                    OnMoveYielded = token => _cooperationGate.WaitUntilCatchIdleAsync(token),
                    BeforeNonWalkActionAsync = token => _cooperationGate.EnterNavNonWalkAsync(token),
                    AfterNonWalkAction = () => _cooperationGate.ExitNavNonWalk(),
                    OnPreview = ev =>
                    {
                        ev.FrameClone?.Dispose();
                        if (!string.IsNullOrWhiteSpace(ev.StatusText))
                            onStatus?.Invoke(ev.StatusText);
                    }
                };

                var result = await _session.RunCoastalLoopAsync(
                    options,
                    onArrival: token => _cooperationGate.WaitUntilCatchIdleAsync(token),
                    ct: ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                if (result.Aborted)
                    throw new OperationCanceledException(result.Message, ct);
                if (result.VisitedStops == 0)
                    throw new InvalidOperationException(result.Message);

                _logger?.LogInformation(
                    "[BeachcombingPatrol] 完成第 {Lap} 圈：{Visited}/{Requested} 点（跳过 {Skipped}），开图 {Opens} 次，闭环={Returned}",
                    lap, result.VisitedStops, result.RequestedVisitStops, result.SkippedStops,
                    result.TotalMapOpens, result.ReturnedToStart);
            } while (repeat && !ct.IsCancellationRequested);
        }
        finally
        {
            _cooperationGate.ExitNavNonWalk();
            _session.ReleaseInputs();
            try
            {
                await _session.RestoreWorldAsync("BeachcombingPatrol").ConfigureAwait(false);
            }
            finally
            {
                _session.ReleaseInputs();
                _cooperationGate.Reset();
            }
        }
    }

    /// <summary>Waits briefly (up to timeoutMs) for the walking thread to release WASD after entering CatchAction.</summary>
    public static bool WaitForWalkStop(IUniversalPatrolSession? session, int timeoutMs = 120)
    {
        if (session is null || !session.IsWalking)
            return true;

        var sw = Stopwatch.StartNew();
        while (session.IsWalking && sw.ElapsedMilliseconds < timeoutMs)
            Thread.Sleep(5);

        return !session.IsWalking;
    }
}
