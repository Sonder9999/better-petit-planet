using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

namespace BetterPetitPlanet.GameTask.Patrol.Trees;

public sealed class TreeJob(ITreeDiscovery discovery, TreeStandPlanner planner, IObstacleOverlay overlay,
    ITreeAxeActions axe, ITreePickupActions pickup, ChopRing? ring = null) : ITreeJob
{
    private readonly ChopRing _ring = ring ?? ChopRing.CalibratedMelee;
    internal static readonly RoutePolicy Policy = new(AllowDiagonal: true, TravelMode.Walk,
        ImmutableHashSet<CellId>.Empty, ImmutableDictionary<CellId, double>.Empty) { PreserveDriftUntilFix = true };

    internal static CellId StartCell(INavigationSession nav)
    {
        var pose = nav.Current.State;
        return NavMath.Round(new(pose.Col, pose.Row), pose.Layer, nav.Grid.Metadata.Spec);
    }

    public async Task<TreeOutcome> HarvestAsync(TreeCandidate tree, INavigationSession nav, CancellationToken ct)
    {
        var obstacles = overlay.Snapshot(Environment.TickCount64);
        // An interaction can leave the estimate just inside a collider. Use the same
        // supported planning origin as RouteExecutor, without changing the measured pose.
        var start = PositionFixSupport.SnapStartFrameToSupported(nav.Grid, obstacles, nav.Current).State;
        var (stands, _) = planner.OrderTrees(nav.Grid, obstacles,
            NavMath.Round(new(start.Col, start.Row), start.Layer, nav.Grid.Metadata.Spec), [tree], _ring, ct);
        if (stands.IsEmpty) return TreeOutcome.Rejected;

        var stand = stands[0];
        var navGoal = stand.Goal with { FacingDeg = NavMath.Wrap360(45 * Math.Round(stand.TrunkYawDeg / 45.0)) };
        var arrival = await TryNavigateAsync(nav, navGoal, ct);
        if (arrival is null) return TreeOutcome.Rejected;
        if (axe is LiveTreeActions live && discovery is AtlasCanopyFilter atlas)
            arrival = await live.AlignAsync(nav.Grid, atlas, stand, arrival, ct).ConfigureAwait(false);
        bool mature = await discovery.VerifyMatureAsync(tree, arrival, ct).ConfigureAwait(false);
        if (!mature && axe is LiveTreeActions liveRetry && discovery is AtlasCanopyFilter atlasRetry)
            (mature, arrival) = await liveRetry.BackstepVerifyAsync(nav.Grid, atlasRetry, stand, arrival, ct).ConfigureAwait(false);
        if (!mature) return TreeOutcome.Rejected;

        int swingsUsed = 0, hits = 0, consecutiveEmpty = 0;
        while (swingsUsed < 3)
        {
            ct.ThrowIfCancellationRequested();
            int attempt = ++swingsUsed;
            var result = await axe.SwingAsync(arrival, stand, attempt, ct);
            if (result != SwingResult.StaminaEmpty) consecutiveEmpty = 0;
            switch (result)
            {
                case SwingResult.Hit:
                    hits++;
                    break;
                case SwingResult.Reflected:
                    return hits == 0 ? TreeOutcome.Reflected : await CollectAsync(nav, arrival, stand, ct);
                case SwingResult.StaminaEmpty:
                    // Only an empty stamina check guarantees the axe never swung.
                    swingsUsed--;
                    if (++consecutiveEmpty <= 2 && await axe.RecoverStaminaAsync(ct)) continue;
                    goto case SwingResult.OutOfFood;
                case SwingResult.OutOfFood:
                    if (hits > 0) await CollectAsync(nav, arrival, stand, ct);
                    return TreeOutcome.OutOfFood;
                case SwingResult.Miss:
                case SwingResult.Unknown:
                    break;
                case SwingResult.Interrupted:
                    return TreeOutcome.Uncertain;
            }
        }

        return hits == 0 ? TreeOutcome.Uncertain : await CollectAsync(nav, arrival, stand, ct);
    }

    private static async Task<Arrival?> TryNavigateAsync(INavigationSession nav, NavGoal goal, CancellationToken ct)
    {
        try
        {
            return await nav.NavigateAsync(goal, Policy, ct);
        }
        catch (InvalidOperationException ex) when (ex is NavPlanException ||
            ex.Message.StartsWith("RouteExecutionFailed:", StringComparison.Ordinal))
        {
            Serilog.Log.Warning("NavV2 TreeRoute: target={Target} failure={Reason}", goal.Cell, ex.Message);
            return null;
        }
    }

    private async Task<TreeOutcome> CollectAsync(INavigationSession nav, Arrival arrival, TreeStand stand,
        CancellationToken ct)
    {
        var initial = await pickup.CollectAtAsync(arrival, stand, ct);
        if (initial == PickupResult.Interrupted) return TreeOutcome.Uncertain;
        bool anyPartial = initial == PickupResult.Partial;
        bool collected = initial == PickupResult.Clean;

        for (int pass = 0; pass < 2; pass++)
        {
            bool clean = true;
            foreach (var goal in stand.PickupRing)
            {
                ct.ThrowIfCancellationRequested();
                var next = await TryNavigateAsync(nav, goal, ct);
                if (next is null)
                {
                    clean = false;
                    continue;
                }

                var result = await pickup.CollectAtAsync(next, stand, ct);
                if (result == PickupResult.Interrupted) return TreeOutcome.Uncertain;
                if (result == PickupResult.Partial) clean = false;
                if (result == PickupResult.Clean) collected = true;
            }

            if (clean) break;
            anyPartial = true;
        }

        // Frame differences alone also occur when the axe misses.
        if (!collected && !anyPartial) return TreeOutcome.Uncertain;
        return anyPartial ? TreeOutcome.Partial : TreeOutcome.Cleared;
    }
}

public sealed class TreeHarvestRunner(IObjectAnchorSource anchors, ITreeDiscovery discovery,
    TreeStandPlanner planner, ITreeJob job, INavigationSession session, IObstacleOverlay overlay, ChopRing? ring = null)
{
    private readonly ChopRing _ring = ring ?? ChopRing.CalibratedMelee;

    public (ImmutableArray<TreeStand> Stands, ImmutableArray<TreeCandidate> Skipped) Discover(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var candidates = anchors.FindCandidates(session.Grid.Metadata.Key, ct);
        var trees = discovery.FilterCanopies(session.Grid, candidates, ct);
        return planner.OrderTrees(session.Grid, overlay.Snapshot(Environment.TickCount64),
            TreeJob.StartCell(session), trees, _ring, ct);
    }

    public async Task<TreeHarvestSummary> HarvestAllAsync(int maxTrees, CancellationToken ct)
    {
        var (stands, skipped) = Discover(ct);
        int verified = 0, cleared = 0, reflected = 0, rejected = 0, partial = 0, uncertain = 0;
        bool outOfFood = false;
        for (int i = 0; i < stands.Length && i < maxTrees; i++)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await job.HarvestAsync(stands[i].Tree, session, ct);
            Serilog.Log.Information("NavV2 TreeOutcome: id={Id} result={Outcome}", stands[i].Tree.Id, outcome);
            if (outcome != TreeOutcome.Rejected) verified++;
            switch (outcome)
            {
                case TreeOutcome.Cleared: cleared++; break;
                case TreeOutcome.Reflected: reflected++; break;
                case TreeOutcome.Rejected: rejected++; break;
                case TreeOutcome.Partial: partial++; break;
                case TreeOutcome.Uncertain: uncertain++; break;
                case TreeOutcome.OutOfFood: outOfFood = true; break;
            }
            if (outOfFood) break;
        }

        return new(stands.Length + skipped.Length, verified, cleared, reflected, rejected, partial,
            uncertain, skipped.Length, outOfFood, outOfFood ? "OutOfFood" : null);
    }
}
