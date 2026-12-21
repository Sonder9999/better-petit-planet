using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using static BetterPetitPlanet.GameTask.Patrol.Fishing.LakeStandGenerator;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing;

public sealed class LakeCoveragePlanner : ILakeCoveragePlanner
{
    internal int NodeLimit { get; init; } = 250_000;
    internal TimeSpan TimeLimit { get; init; } = TimeSpan.FromSeconds(5);

    public CoveragePlan Solve(INavGridProvider grid, ObstacleView obstacles, CellId start,
        CastSector sector, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (grid.Metadata.Key != obstacles.Map) throw new NavPlanException("StaleRequest", start, "obstacles");
        if (!double.IsFinite(sector.RMinM + sector.RMaxM + sector.FovDeg + sector.AimErrorM + sector.HeadingErrorDeg)
            || sector.RMinM < 0 || sector.RMaxM <= sector.RMinM || sector.AimErrorM < 0 ||
            sector.FovDeg is <= 0 or > 360 || sector.HeadingErrorDeg < 0)
            throw new ArgumentOutOfRangeException(nameof(sector));

        var generator = new LakeStandGenerator(grid, obstacles, ct);
        var model = new CastSectorModel(grid, obstacles, sector);
        var lakes = generator.Lakes();
        var travel = generator.Travel(start);
        var candidates = lakes.ToDictionary(l => l, l => generator.Casts(l, model, travel).ToArray());
        var gaps = ImmutableHashSet.CreateBuilder<CellId>();
        var selected = new List<PatrolStop>();
        var bodies = new Dictionary<CellId, int>();
        int lower = 0;
        bool proven = true;
        var budget = new Budget(NodeLimit, TimeLimit, ct);
        var lakeGroups = sector.IsCalibrated
            ? lakes.Select(l => new List<Lake> { l })
            : Groups(candidates);
        foreach (var group in lakeGroups)
        {
            ct.ThrowIfCancellationRequested();
            var targets = new List<CellId>();
            var actions = new Dictionary<(CellId, int), Cast>();
            foreach (var lake in group)
            {
                foreach (var c in candidates[lake])
                {
                    var key = (c.Stand, c.Yaw);
                    var bits = c.Bits << targets.Count;
                    if (actions.TryGetValue(key, out var other)) bits |= other.Bits;
                    actions[key] = c with { Bits = bits };
                }
                targets.AddRange(lake.Targets);
                foreach (var q in lake.Targets) bodies.Add(q, lake.Id);
            }
            var required = Union(actions.Values.Select(c => c.Bits));
            for (int i = 0; i < targets.Count; i++)
                if ((required & (BigInteger.One << i)).IsZero) gaps.Add(targets[i]);
            if (required.IsZero) continue;

            var result = Search(actions.Values.ToArray(), required, travel, budget);
            lower += result.Lower;
            proven &= result.Proven;
            foreach (var cast in result.Best)
            {
                var covered = Indices(cast.Bits).Select(i => targets[i]).ToImmutableHashSet();
                int body = bodies[targets[(int)BigInteger.TrailingZeroCount(cast.Bits)]];
                selected.Add(new(new(cast.Stand, sector.IsCalibrated ? .7 : 1.15, false, null), cast.Yaw, body, covered,
                    ViewYawDeg: CastSectorModel.ViewYawDeg(cast.Yaw)));
            }
        }
        var stops = Order(selected, start, travel, generator, bodies, ct);
        int count = bodies.Count;
        return new(stops, gaps.ToImmutable(), proven && gaps.Count == 0 && count > 0, lower,
            count == 0 ? 0 : (count - gaps.Count) / (double)count, count, [.. lakes.Select(l => l.Id)])
        {
            UnknownWaterCells = generator.UnknownWaterCells,
            UnreachableBanks = lakes.SelectMany(l => l.Banks).Distinct().Count(p => !travel.ContainsKey(p))
        };
    }

    private static IEnumerable<List<Lake>> Groups(Dictionary<Lake, Cast[]> candidates)
    {
        var owners = candidates.SelectMany(kv => kv.Value.Select(c => c.Stand).Distinct()
            .Select(p => (p, kv.Key))).ToLookup(x => x.p, x => x.Key);
        var seen = new HashSet<Lake>();
        foreach (var lake in candidates.Keys)
        {
            if (!seen.Add(lake)) continue;
            var group = new List<Lake> { lake };
            for (int i = 0; i < group.Count; i++)
                foreach (var c in candidates[group[i]])
                foreach (var other in owners[c.Stand])
                    if (seen.Add(other)) group.Add(other);
            yield return group;
        }
    }

    private static ImmutableArray<PatrolStop> Order(List<PatrolStop> selected, CellId start,
        Dictionary<CellId, double> travel, LakeStandGenerator generator, Dictionary<CellId, int> bodies,
        CancellationToken ct)
    {
        var byStand = selected.ToLookup(s => s.Goal.Cell);
        var pending = byStand.Select(g => g.Key).ToHashSet();
        var stands = new List<CellId>(pending.Count);
        var costFrom = new Dictionary<CellId, Dictionary<CellId, double>> { [start] = travel };
        var current = start;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dist = costFrom[current];
            var next = pending.MinBy(p => dist.GetValueOrDefault(p, double.PositiveInfinity));
            if (!dist.ContainsKey(next)) throw new NavPlanException("LakeDisconnected", next, $"from={current}");
            stands.Add(next);
            pending.Remove(next);
            current = next;
            if (pending.Count > 0)
                costFrom[current] = generator.Travel(current, pending);
        }

        // 2-opt tour refinement across distinct lake stands to eliminate inter-pond backtracking.
        if (stands.Count >= 4 && stands.Count <= 48)
        {
            var allStands = stands.ToHashSet();
            foreach (var s in stands)
            {
                ct.ThrowIfCancellationRequested();
                if (!costFrom.TryGetValue(s, out var map) || allStands.Any(o => o != s && !map.ContainsKey(o)))
                    costFrom[s] = generator.Travel(s, allStands);
            }
            double Leg(CellId a, CellId b) =>
                a == b ? 0 : costFrom.TryGetValue(a, out var m) && m.TryGetValue(b, out double c) ? c : double.PositiveInfinity;
            bool improved = true;
            for (int pass = 0; pass < 16 && improved; pass++)
            {
                improved = false;
                for (int i = 0; i < stands.Count - 2; i++)
                {
                    var prev = i == 0 ? start : stands[i - 1];
                    for (int k = i + 1; k < stands.Count - 1; k++)
                    {
                        double before = Leg(prev, stands[i]) + Leg(stands[k], stands[k + 1]);
                        double after = Leg(prev, stands[k]) + Leg(stands[i], stands[k + 1]);
                        if (after + 1e-3 < before)
                        {
                            stands.Reverse(i, k - i + 1);
                            improved = true;
                        }
                    }
                }
            }
        }

        var ordered = new List<PatrolStop>(selected.Count);
        var previous = start;
        foreach (var next in stands)
        {
            foreach (var stop in byStand[next].OrderBy(s => s.WaterYawDeg))
            {
                ordered.Add(stop with { Goal = stop.Goal with { KeyTarget = previous.Layer != next.Layer } });
                previous = next;
            }
        }
        var seen = new HashSet<int>();
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            var s = ordered[i];
            bool last = false;
            foreach (var q in s.Covered) last |= seen.Add(bodies[q]);
            if (last) ordered[i] = s with { Goal = s.Goal with { KeyTarget = true } };
        }
        return [.. ordered];
    }

    private static BigInteger Union(IEnumerable<BigInteger> sets) =>
        sets.Aggregate(BigInteger.Zero, (a, b) => a | b);

    private static IEnumerable<int> Indices(BigInteger bits)
    {
        while (!bits.IsZero)
        {
            yield return (int)BigInteger.TrailingZeroCount(bits);
            bits &= bits - 1;
        }
    }

    internal sealed class Budget(int nodes, TimeSpan limit, CancellationToken ct)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        internal bool Expired { get; private set; }

        internal bool Enter()
        {
            ct.ThrowIfCancellationRequested();
            Expired |= --nodes < 0 || _clock.Elapsed >= limit;
            return !Expired;
        }
    }

    // First search unions of all headings per stand. Once the stands are fixed,
    // the nested search prices individual casts without charging a second visit.
    internal static (Cast[] Best, int Lower, bool Proven) Search(Cast[] casts, BigInteger required,
        Dictionary<CellId, double> travel, Budget budget)
    {
        var groups = casts.GroupBy(c => c.Stand).Select(g => g.ToArray()).ToArray();
        var stations = new List<Cast[]>();
        foreach (var group in groups)
        {
            // A cross-stand substitution is safe only if no other heading loses sharing.
            var kept = group.Where(b => !(group.Length == 1 ? casts : group).Any(a =>
                a != b && (a.Bits & b.Bits) == b.Bits &&
                (a.Stand == b.Stand
                    ? a.TurnSeconds < b.TurnSeconds || a.TurnSeconds == b.TurnSeconds &&
                        (a.Bits != b.Bits || a.Yaw < b.Yaw)
                    : a.Bits != b.Bits && a.TurnSeconds <= b.TurnSeconds &&
                        travel[a.Stand] <= travel[b.Stand]))).ToArray();
            if (kept.Length > 0) stations.Add(kept);
        }

        var stands = new Cover(stations.Select(s => Union(s.Select(c => c.Bits))).ToArray(), required);
        Cast[] best = [];
        var score = (Stands: int.MaxValue, Casts: int.MaxValue, Seconds: double.PositiveInfinity);
        Evaluate(stands.Greedy(), greedyOnly: true);
        stands.Visit(budget, () => score.Stands, ids => Evaluate(ids, greedyOnly: false));
        return (best, budget.Expired ? stands.LowerBound : score.Stands, !budget.Expired);

        void Evaluate(List<int> ids, bool greedyOnly)
        {
            if (ids.Count > score.Stands) return;
            var choices = ids.SelectMany(i => stations[i]).ToArray();
            // Bits appearing in exactly one heading force that action. Eliminate
            // them before building the residual incidence lists for this leaf.
            BigInteger seen = 0, repeated = 0;
            foreach (var choice in choices)
            {
                repeated |= seen & choice.Bits;
                seen |= choice.Bits;
            }
            var unique = required & ~repeated;
            var forced = choices.Where(c => !(c.Bits & unique).IsZero).ToArray();
            var left = required & ~Union(forced.Select(c => c.Bits));
            // The tie-break estimates one independent approach per stand plus
            // a reversible camera turn and body pulse per selected heading.
            double approach = ids.Sum(i => travel[stations[i][0].Stand]) + forced.Sum(c => c.TurnSeconds);
            int Limit() => ids.Count == score.Stands ? score.Casts - forced.Length : int.MaxValue;
            if (left.IsZero)
            {
                Accept([]);
                return;
            }
            if (Limit() <= 0) return;
            choices = choices.Where(c => !(c.Bits & left).IsZero).ToArray();
            var headings = new Cover(choices.Select(c => c.Bits & left).ToArray(), left);
            if (headings.LowerBound > Limit()) return;
            if (greedyOnly) Accept(headings.Greedy());
            else headings.Visit(budget, Limit, Accept);

            void Accept(List<int> actions)
            {
                var next = (ids.Count, forced.Length + actions.Count, approach + actions.Sum(i => choices[i].TurnSeconds));
                if (next.CompareTo(score) >= 0) return;
                score = next;
                best = [.. forced, .. actions.Select(i => choices[i])];
            }
        }
    }

    private sealed class Cover
    {
        private readonly BigInteger[] _sets;
        private readonly BigInteger _required;
        private readonly int[][] _options;
        private readonly bool[] _excluded;
        private readonly List<int> _path = [];
        internal int LowerBound { get; }

        internal Cover(BigInteger[] sets, BigInteger required)
        {
            _sets = sets;
            _required = required;
            _excluded = new bool[sets.Length];
            var options = Enumerable.Range(0, (int)required.GetBitLength()).Select(_ => new List<int>()).ToArray();
            for (int i = 0; i < sets.Length; i++)
                foreach (int q in Indices(sets[i])) options[q].Add(i);
            _options = options.Select(list => list.ToArray()).ToArray();
            LowerBound = Bound(required, out _);
        }

        private int Gain(int i, BigInteger left) => (int)BigInteger.PopCount(_sets[i] & left);

        internal List<int> Greedy()
        {
            var result = _options.Where(o => o.Length == 1).Select(o => o[0]).Distinct().ToList();
            var left = _required & ~Union(result.Select(i => _sets[i]));
            while (!left.IsZero)
            {
                int i = Enumerable.Range(0, _sets.Length).MaxBy(j => Gain(j, left));
                result.Add(i);
                left &= ~_sets[i];
            }
            for (int i = result.Count - 1; i >= 0; i--)
                if (Union(result.Where(j => j != result[i]).Select(j => _sets[j])) == _required)
                    result.RemoveAt(i);
            return result;
        }

        // Combine the volume bound with a packing of targets having disjoint choices.
        private int Bound(BigInteger left, out int[] pivot)
        {
            pivot = [];
            int fewest = int.MaxValue, maxGain = 0, packing = 0;
            for (int i = 0; i < _sets.Length; i++)
                if (!_excluded[i]) maxGain = Math.Max(maxGain, Gain(i, left));
            if (maxGain == 0) return int.MaxValue;
            BigInteger packed = 0;
            foreach (int q in Indices(left))
            {
                bool independent = (packed & (BigInteger.One << q)).IsZero;
                int count = 0;
                foreach (int i in _options[q])
                {
                    if (_excluded[i]) continue;
                    count++;
                    if (independent) packed |= _sets[i];
                }
                if (count == 0) return int.MaxValue;
                if (independent) packing++;
                if (count < fewest) (fewest, pivot) = (count, _options[q]);
            }
            return Math.Max(packing, ((int)BigInteger.PopCount(left) + maxGain - 1) / maxGain);
        }

        internal void Visit(Budget budget, Func<int> limit, Action<List<int>> accept)
        {
            Branch(_required);

            void Branch(BigInteger left)
            {
                if (!budget.Enter()) return;
                if (left.IsZero)
                {
                    accept(_path);
                    return;
                }
                if (Bound(left, out var pivot) > limit() - _path.Count) return;
                // A singleton pivot forces its only option. Exclude earlier alternatives
                // from later siblings to visit each feasible combination at most once.
                var choices = pivot.Where(i => !_excluded[i]).OrderByDescending(i => Gain(i, left)).ToArray();
                foreach (int i in choices)
                {
                    _path.Add(i);
                    Branch(left & ~_sets[i]);
                    _path.RemoveAt(_path.Count - 1);
                    _excluded[i] = true;
                    if (budget.Expired) break;
                }
                foreach (int i in choices) _excluded[i] = false;
            }
        }
    }
}
