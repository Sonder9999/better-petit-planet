using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Core.Config;
using OpenCvSharp;
using static BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.LakeStandGenerator;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

/// <summary>
/// Inland lake fishing patrol strategy: minimal stand set-cover planning with 2-opt ordering,
/// straight-on pond facing, and strict adjacent-pond ray isolation.
/// </summary>
public sealed class InlandLakeFishingStrategy(CastSector? sector = null) : IFishingPatrolStrategy
{
    private readonly CastSector _sector = sector ?? CastSector.InlandLive;

    public FishingPatrolMode Mode => FishingPatrolMode.InlandLakePatrol;
    public bool IsInland => true;
    internal int NodeLimit { get; init; } = 250_000;
    internal TimeSpan TimeLimit { get; init; } = TimeSpan.FromSeconds(5);

    public FishingPatrolPlan Plan(INavGridProvider grid, ObstacleView obstacles, CellId start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (grid.Metadata.Key != obstacles.Map) throw new NavPlanException("StaleRequest", start, "obstacles");
        if (!double.IsFinite(_sector.RMinM + _sector.RMaxM + _sector.FOVDeg + _sector.AimErrorM + _sector.HeadingErrorDeg)
            || _sector.RMinM < 0 || _sector.RMaxM <= _sector.RMinM || _sector.AimErrorM < 0 ||
            _sector.FOVDeg is <= 0 or > 360 || _sector.HeadingErrorDeg < 0)
            throw new ArgumentOutOfRangeException(nameof(sector));

        var generator = new LakeStandGenerator(grid, obstacles, ct);
        var model = new CastSectorModel(grid, obstacles, _sector);
        var lakes = generator.Lakes();
        var travel = generator.Travel(start);
        var candidates = lakes.ToDictionary(l => l, l => generator.Casts(l, model, travel).ToArray());
        var gaps = ImmutableHashSet.CreateBuilder<CellId>();
        var selected = new List<PatrolStop>();
        var bodies = new Dictionary<CellId, int>();
        var budget = new Budget(NodeLimit, TimeLimit, ct);
        var lakeGroups = _sector.IsCalibrated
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
            foreach (var cast in result.Best)
            {
                var covered = Indices(cast.Bits).Select(i => targets[i]).ToImmutableHashSet();
                int body = bodies[targets[(int)BigInteger.TrailingZeroCount(cast.Bits)]];
                double viewYaw = NavMath.Wrap180(45 * Math.Round(cast.Yaw / 45.0));
                selected.Add(new(new(cast.Stand, _sector.IsCalibrated ? .7 : 1.15, false, null), cast.Yaw, body, covered,
                    ViewYawDeg: viewYaw));
            }
        }

        var stops = Order(selected, start, travel, generator, bodies, ct);
        double ratio = bodies.Count == 0 ? 0 : (bodies.Count - gaps.Count) / (double)bodies.Count;
        var policy = new RoutePolicy(true, TravelMode.Walk, [], ImmutableDictionary<CellId, double>.Empty)
        {
            TurnPenaltySeconds = 0.25,
            PreserveDriftUntilFix = true,
            AllowMapFixInView = true
        };
        return new FishingPatrolPlan(Mode, stops, policy, [], ratio, 0);
    }

    public Func<double, double, bool>? CreateTargetFilter(INavGridProvider grid, PatrolStop stop, TwinState pose) =>
        (nx, ny) => InCastWindow(stop, pose, nx, ny, grid);

    /// <summary>
    /// Accepts shadows belonging to the current pond while rejecting shadows across a dry dike or in an adjacent pond.
    /// </summary>
    public static bool InCastWindow(PatrolStop stop, TwinState pose, double nx, double ny, INavGridProvider? grid)
    {
        if (stop.WaterBodyId is not int bodyId) return false;
        if (grid is null)
        {
            if (ny is < .24 or > .56 || Math.Abs(nx - .5) > .18) return false;
            double side0 = (nx - .5) / .067, forward0 = (.63 - ny) / .085;
            var (x0, y0) = NavMath.Unit(pose.CameraYawDeg);
            double col0 = pose.Col + forward0 * x0 - side0 * y0;
            double row0 = pose.Row + forward0 * y0 + side0 * x0;
            foreach (var cell in stop.Covered)
                if (NavMath.Distance(cell.Col - col0, cell.Row - row0) <= .9) return true;
            return false;
        }

        bool adjacentOtherPond = HasAdjacentOtherPond(grid, pose, bodyId);
        double maxHalfWidth = adjacentOtherPond ? 0.22 : 0.28;
        if (ny is < .18 or > .58 || Math.Abs(nx - .5) > maxHalfWidth) return false;
        double side = (nx - .5) / .067, forward = (.63 - ny) / .085;
        if (forward is < 0.7 or > 5.8) return false;
        var (ux, uy) = NavMath.Unit(pose.CameraYawDeg);
        double col = pose.Col + forward * ux - side * uy;
        double row = pose.Row + forward * uy + side * ux;
        double distCells = NavMath.Distance(col - pose.Col, row - pose.Row);
        if (distCells is < 0.8 or > 6.2) return false;

        int tc = (int)Math.Round(col), tr = (int)Math.Round(row);
        foreach (var exact in grid.At(tc, tr))
            if ((exact.Tags & Region.Water) != 0 && exact.WaterBodyId != bodyId) return false;

        int steps = Math.Max(4, (int)Math.Ceiling(distCells * 2.5));
        bool enteredTargetPond = false;
        double maxDryRun = adjacentOtherPond ? 1.8 : 2.3;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            int sc = (int)Math.Round(pose.Col + (col - pose.Col) * t);
            int sr = (int)Math.Round(pose.Row + (row - pose.Row) * t);
            var cells = grid.At(sc, sr);
            if (cells.IsEmpty) return false;
            bool hasTargetWater = false, hasOtherWater = false, hasDryLand = false;
            foreach (var c in cells)
            {
                if ((c.Tags & (Region.Cliff | Region.Waterfall | Region.Ocean)) != 0) return false;
                if ((c.Tags & Region.Water) != 0)
                {
                    if (c.WaterBodyId == bodyId) hasTargetWater = true;
                    else hasOtherWater = true;
                }
                else if (c.Id.Layer == pose.Layer) hasDryLand = true;
            }
            if (hasOtherWater && !hasTargetWater) return false;
            if (hasTargetWater) enteredTargetPond = true;
            else if (enteredTargetPond && hasDryLand && i < steps) return false;
            else if (!enteredTargetPond && distCells * t > maxDryRun) return false;
        }

        double minTargetDist = double.PositiveInfinity, minOtherDist = double.PositiveInfinity;
        for (int dr = -1; dr <= 1; dr++)
        for (int dc = -1; dc <= 1; dc++)
        {
            double d = NavMath.Distance(tc + dc - col, tr + dr - row);
            if (d > 1.15) continue;
            foreach (var c in grid.At(tc + dc, tr + dr))
            {
                if ((c.Tags & Region.Water) == 0) continue;
                if (c.WaterBodyId == bodyId) minTargetDist = Math.Min(minTargetDist, d);
                else minOtherDist = Math.Min(minOtherDist, d);
            }
        }
        return double.IsFinite(minTargetDist) && minTargetDist + 0.15 < minOtherDist;
    }

    public static bool DistantBank(Mat frame)
    {
        if (frame.Width < 200 || frame.Height < 200 || frame.Channels() is not (3 or 4)) return false;
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(200, 200), interpolation: InterpolationFlags.Area);
        using var bgr = new Mat();
        if (small.Channels() == 4) Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var pixels = (bgr.Empty() ? small : bgr).GetGenericIndexer<Vec3b>();
        int near = 0, far = 0;
        for (int y = 46; y <= 122; y++)
        {
            int votes = 0;
            for (int x = 70; x <= 130; x++)
            {
                if (x is > 90 and < 110) continue;
                var above = pixels[y - 2, x];
                var below = pixels[y + 2, x];
                if (above.Item0 - above.Item2 < 12 || above.Item1 - above.Item2 < 12) continue;
                if (Math.Abs(above.Item0 - below.Item0) > 14 || Math.Abs(above.Item1 - below.Item1) > 14 ||
                    Math.Abs(above.Item2 - below.Item2) > 14) votes++;
            }
            if (y >= 86) near = Math.Max(near, votes);
            else if (y <= 82) far = Math.Max(far, votes);
        }
        return near < 16 && far >= 21;
    }

    private static bool HasAdjacentOtherPond(INavGridProvider grid, TwinState pose, int targetBodyId)
    {
        int pc = (int)Math.Round(pose.Col), pr = (int)Math.Round(pose.Row);
        for (int dr = -3; dr <= 3; dr++)
        for (int dc = -3; dc <= 3; dc++)
            foreach (var c in grid.At(pc + dc, pr + dr))
                if ((c.Tags & Region.Water) != 0 && c.WaterBodyId is int id && id != targetBodyId)
                    return true;
        return false;
    }

    private static IEnumerable<List<Lake>> Groups(Dictionary<Lake, Cast[]> candidates)
    {
        var owners = candidates.SelectMany(kv => kv.Value.Select(c => c.Stand).Distinct().Select(p => (p, kv.Key))).ToLookup(x => x.p, x => x.Key);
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
        Dictionary<CellId, double> travel, LakeStandGenerator generator, Dictionary<CellId, int> bodies, CancellationToken ct)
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

    private sealed class Budget(int nodes, TimeSpan limit, CancellationToken ct)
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

    private static (Cast[] Best, int Lower, bool Proven) Search(Cast[] casts, BigInteger required,
        Dictionary<CellId, double> travel, Budget budget)
    {
        var groups = casts.GroupBy(c => c.Stand).Select(g => g.ToArray()).ToArray();
        var stations = new List<Cast[]>();
        foreach (var group in groups)
        {
            var kept = group.Where(b => !(group.Length == 1 ? casts : group).Any(a =>
                a != b && (a.Bits & b.Bits) == b.Bits &&
                (a.Stand == b.Stand
                    ? a.TurnSeconds < b.TurnSeconds || a.TurnSeconds == b.TurnSeconds && (a.Bits != b.Bits || a.Yaw < b.Yaw)
                    : a.Bits != b.Bits && a.TurnSeconds <= b.TurnSeconds && travel[a.Stand] <= travel[b.Stand]))).ToArray();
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
            BigInteger seen = 0, repeated = 0;
            foreach (var choice in choices) { repeated |= seen & choice.Bits; seen |= choice.Bits; }
            var unique = required & ~repeated;
            var forced = choices.Where(c => !(c.Bits & unique).IsZero).ToArray();
            var left = required & ~Union(forced.Select(c => c.Bits));
            double approach = ids.Sum(i => travel[stations[i][0].Stand]) + forced.Sum(c => c.TurnSeconds);
            int Limit() => ids.Count == score.Stands ? score.Casts - forced.Length : int.MaxValue;
            if (left.IsZero) { Accept([]); return; }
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
                if (left.IsZero) { accept(_path); return; }
                if (Bound(left, out var pivot) > limit() - _path.Count) return;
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
