using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Planning;

internal sealed record BodyCoverage(int BodyId, int Covered, int Total, ImmutableArray<string> Reasons)
{
    internal double Ratio => (double)Covered / Total;
}

internal sealed record SpotSelection(ImmutableArray<FishingSpot> Spots, ImmutableArray<BodyCoverage> Coverage,
    bool TimedOut);

internal sealed class SpotSelector(FishingTourConfig config, MotionProfile profile, double metersPerCell)
{
    private readonly ViewCostTable _views = new(config, profile);
    private sealed record Candidate(FishingSpot Spot, double Seconds, (int Index, BigInteger Mask, bool Single)[] Parts);

    internal double Seconds(FishingSpot spot) => spot.StopOverheadSec + spot.PenaltySec +
        _views.Visit(spot.ViewYawDeg) + spot.LengthCells * metersPerCell / profile.Walk;

    internal static FishingSites Filter(FishingSites sites, IReadOnlySet<string> excluded) => excluded.Count == 0
        ? sites : sites with { Candidates = sites.Candidates.RemoveAll(s => excluded.Contains(s.Id)) };

    internal SpotSelection Select(FishingSites sites, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        bool expired = false;
        bool OutOfTime()
        {
            ct.ThrowIfCancellationRequested();
            return expired |= timer.ElapsedMilliseconds >= config.SelectorTimeLimitMs;
        }

        var bodies = sites.Bodies;
        var indices = bodies.Select((b, i) => (b.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var quota = bodies.Select(b => (int)Math.Ceiling(b.Count * config.BodyCoverageTarget)).ToArray();
        var candidates = new List<Candidate>();
        foreach (var spot in sites.Candidates)
        {
            if (OutOfTime()) break;
            candidates.Add(new(spot, Seconds(spot), spot.WaterBodyIds.Select(id =>
            {
                int i = indices[id];
                var mask = bodies[i].Mask & spot.Covered;
                return (i, mask, Single(bodies[i], mask));
            }).ToArray()));
        }

        var covered = new BigInteger[bodies.Length];
        var credit = new int[bodies.Length];
        var chosen = new List<Candidate>();
        while (!OutOfTime())
        {
            Candidate? best = null;
            double bestScore = 0;
            foreach (var c in candidates)
            {
                if (OutOfTime()) break;
                int gain = 0;
                foreach (var (i, mask, single) in c.Parts)
                {
                    if (credit[i] >= quota[i]) continue;
                    gain += single ? quota[i] - credit[i] : Math.Min(quota[i] - credit[i], Count(mask & ~covered[i]));
                }
                if (gain == 0) continue;
                double score = gain / c.Seconds;
                if (best is null || score > bestScore || score == bestScore && Count(c.Spot.Covered) > Count(best.Spot.Covered))
                    (best, bestScore) = (c, score);
            }
            if (best is null) break;
            chosen.Add(best);
            foreach (var (i, mask, single) in best.Parts)
            {
                covered[i] |= mask;
                credit[i] = single ? quota[i] : Math.Max(credit[i], Math.Min(quota[i], Count(covered[i])));
            }
        }

        // Preserve the best attainable count even for a pond whose quota is physically impossible.
        // Test one added candidate against all removable stops, most expensive first.
        bool Removable(Candidate old, Candidate? replacement)
        {
            foreach (var (i, _, _) in old.Parts)
            {
                var body = bodies[i];
                BigInteger union = (replacement?.Spot.Covered ?? 0) & body.Mask;
                if (Single(body, union)) continue;
                bool enough = false;
                foreach (var other in chosen)
                {
                    if (ReferenceEquals(other, old)) continue;
                    var part = other.Spot.Covered & body.Mask;
                    if (Single(body, part)) { enough = true; break; }
                    union |= part;
                }
                if (!enough && Count(union) < credit[i]) return false;
            }
            return true;
        }

        // Remove redundant visits, then try one insertion at a time. An insertion can make
        // several points redundant (especially when a sweep replaces an entire bank).
        foreach (var old in chosen.OrderByDescending(c => c.Seconds).ToArray())
        {
            if (OutOfTime()) break;
            if (Removable(old, null)) chosen.Remove(old);
        }
        foreach (var candidate in candidates.OrderByDescending(c => Count(c.Spot.Covered)))
        {
            if (OutOfTime()) break;
            if (chosen.Contains(candidate)) continue;
            var affected = chosen.Where(c => !(c.Spot.Covered & candidate.Spot.Covered).IsZero)
                .OrderByDescending(c => c.Seconds).ToArray();
            if (affected.Sum(c => c.Seconds) <= candidate.Seconds) continue;
            var removed = new List<Candidate>();
            foreach (var old in affected)
            {
                if (OutOfTime()) break;
                if (!Removable(old, candidate)) continue;
                chosen.Remove(old);
                removed.Add(old);
            }
            if (removed.Sum(c => c.Seconds) > candidate.Seconds) chosen.Add(candidate);
            else chosen.AddRange(removed);
        }

        // Consolidate greedy 3-for-2 splits on a single water body (e.g. two stops 1-2 cells apart on a medium pond):
        // if two well-placed candidates achieve the full body credit, replace the 3+ single-body stops with the pair.
        for (int b = 0; b < bodies.Length && !OutOfTime(); b++)
        {
            var body = bodies[b];
            var bodyChosen = chosen.Where(c => c.Spot.Kind == SpotKind.Point &&
                c.Parts.Length == 1 && c.Parts[0].Index == b).ToArray();
            if (bodyChosen.Length < 3) continue;
            var pool = candidates
                .Where(c => c.Spot.Kind == SpotKind.Point && c.Parts.Any(p => p.Index == b))
                .OrderByDescending(c => Count(c.Spot.Covered & body.Mask))
                .Take(24)
                .ToArray();
            BigInteger baseOther = BigInteger.Zero;
            foreach (var c in chosen)
            {
                if (bodyChosen.Contains(c)) continue;
                baseOther |= c.Spot.Covered & body.Mask;
            }
            (Candidate A, Candidate B, double Cost, int Cov)? bestPair = null;
            for (int i = 0; i < pool.Length && !OutOfTime(); i++)
            for (int j = i + 1; j < pool.Length; j++)
            {
                var union = baseOther | ((pool[i].Spot.Covered | pool[j].Spot.Covered) & body.Mask);
                int cov = Count(union);
                if (cov < credit[b]) continue;
                double cost = pool[i].Seconds + pool[j].Seconds;
                if (bestPair is null || cost < bestPair.Value.Cost ||
                    cost == bestPair.Value.Cost && cov > bestPair.Value.Cov)
                    bestPair = (pool[i], pool[j], cost, cov);
            }
            if (bestPair is { } pair && pair.Cost < bodyChosen.Sum(c => c.Seconds))
            {
                foreach (var old in bodyChosen) chosen.Remove(old);
                if (!chosen.Contains(pair.A)) chosen.Add(pair.A);
                if (!chosen.Contains(pair.B)) chosen.Add(pair.B);
            }
        }
        var spots = chosen.Select(c => c.Spot).ToImmutableArray();
        return new(spots, Report(bodies, spots, expired), expired);
    }

    private static int Count(BigInteger bits) => (int)BigInteger.PopCount(bits);
    private bool Single(WaterBody body, BigInteger bits) => body.Count <= config.SmallPondCells &&
        Count(bits) >= Math.Ceiling(body.Count * config.SmallPondSingleSpotTarget);

    internal ImmutableArray<BodyCoverage> Report(ImmutableArray<WaterBody> bodies,
        ImmutableArray<FishingSpot> selected, bool timedOut, BigInteger failed = default)
    {
        var all = selected.Aggregate(BigInteger.Zero, (a, s) => a | s.Covered);
        return [.. bodies.Select(b =>
        {
            int count = Count(all & b.Mask);
            var missing = b.Mask & ~all;
            var reasons = ImmutableArray.CreateBuilder<string>();
            if (!(missing & b.Unknown).IsZero) reasons.Add("UnknownWater");
            if (!(missing & (b.Unreachable | failed)).IsZero) reasons.Add("Unreachable");
            if (!(missing & b.Height).IsZero) reasons.Add("HeightDifference");
            if (!(missing & b.Occluded).IsZero) reasons.Add("Occluded");
            if (count < Math.Ceiling(b.Count * config.BodyCoverageTarget))
            {
                if (selected.Any(s => Single(b, b.Mask & s.Covered))) reasons.Add("SmallPondSingleSpot");
                else if (timedOut) reasons.Add("SelectorTimeout");
            }
            return new BodyCoverage(b.Id, count, b.Count, reasons.ToImmutable());
        })];
    }
}
