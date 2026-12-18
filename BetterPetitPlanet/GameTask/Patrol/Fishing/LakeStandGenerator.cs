using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing;

internal sealed class LakeStandGenerator(INavGridProvider grid, ObstacleView obstacles, CancellationToken ct)
{
    internal sealed record Lake(int Id, CellId[] Targets, CellId[] Banks);
    internal sealed record Cast(CellId Stand, int Yaw, BigInteger Bits, double TurnSeconds);
    private const double MaxBankRiseM = .45;
    private static readonly (int X, int Y)[] Axes = [(1, 0), (-1, 0), (0, 1), (0, -1)];
    private static readonly MotionProfile Profile = new();
    private readonly TimeCostSearch _search = new(grid, obstacles,
        new(true, TravelMode.Walk, [], ImmutableDictionary<CellId, double>.Empty),
        new(Profile, grid.Metadata.Spec.MetersPerCell));

    internal int UnknownWaterCells { get; private set; }

    internal List<Lake> Lakes()
    {
        UnknownWaterCells = 0;
        var water = new Dictionary<CellId, NavCell>();
        var sea = new Queue<CellId>();
        foreach (var c in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if ((c.Tags & Region.Ocean) != 0) sea.Enqueue(c.Id);
            else if ((c.Tags & Region.Water) != 0 && (c.Tags & Region.Waterfall) == 0)
                water.Add(c.Id, c);
        }
        // Flood before excluding unknown landing cells so they cannot split a sea inlet.
        while (sea.TryDequeue(out var id))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var next in Neighbors(id))
                if (water.Remove(next)) sea.Enqueue(next);
        }

        var lakes = new List<Lake>();
        var used = new HashSet<int>();
        int fallback = water.Values.Select(c => c.WaterBodyId ?? 0).DefaultIfEmpty().Max();
        foreach (var seed in water.Values.ToArray())
        {
            if (!water.Remove(seed.Id)) continue;
            var body = new List<NavCell> { seed };
            for (int i = 0; i < body.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var next in Neighbors(body[i].Id))
                    if (water.TryGetValue(next, out var n) &&
                        (n.BankLayer ?? n.Id.Layer) == (seed.BankLayer ?? seed.Id.Layer))
                    {
                        water.Remove(next);
                        body.Add(n);
                    }
            }
            body.RemoveAll(c => (c.Tags & Region.Cliff) != 0);
            UnknownWaterCells += body.RemoveAll(c => c.Surface == Surface.Unknown &&
                c.WaterSurfaceM is null && c.BankLayer is null);
            if (body.Count == 0) continue;
            var banks = NearbyBanks(body);
            double? surface = body.Min(c => c.WaterSurfaceM);
            // At waterfall mouths the reported surface can belong to the upper pool.
            // Never let that label promote a terrace over the lowest surveyed shore.
            int layer = seed.BankLayer ?? seed.Id.Layer;
            banks.RemoveWhere(c => c.Id.Layer > layer || c.ElevationM - surface >= MaxBankRiseM);
            if (banks.Count > 0) layer = banks.Min(c => c.Id.Layer);
            banks.RemoveWhere(c => c.Id.Layer != layer);
            double? low = banks.Min(c => c.ElevationM);
            if (surface is null && low is null && seed.BankLayer is null)
            {
                UnknownWaterCells += body.Count;
                continue;
            }
            // Reference all valid low banks before eliminating inaccessible ones.
            banks.RemoveWhere(c => c.ElevationM - low >= MaxBankRiseM);
            int number = seed.WaterBodyId is int known && used.Add(known) ? known : ++fallback;
            lakes.Add(new(number, body.Select(c => c.Id).ToArray(), banks.Select(c => c.Id).ToArray()));
        }
        return lakes;
    }

    private static IEnumerable<CellId> Neighbors(CellId p)
    {
        foreach (var (x, y) in Axes) yield return new(p.Col + x, p.Row + y, p.Layer);
    }

    private HashSet<NavCell> NearbyBanks(List<NavCell> body)
    {
        var banks = new HashSet<NavCell>();
        // Include the second row behind an unsupported lip (1.2 m on the island grid).
        foreach (var c in body)
        {
            ct.ThrowIfCancellationRequested();
            for (int y = -2; y <= 2; y++)
            for (int x = -2; x <= 2; x++)
            {
                if (x * x + y * y > 4) continue;
                foreach (var n in grid.At(c.Id.Col + x, c.Id.Row + y))
                    if (CoastContour.Dry(n)) banks.Add(n);
            }
        }
        return banks;
    }

    internal IEnumerable<Cast> Casts(Lake lake, CastSectorModel model, Dictionary<CellId, double> reachable)
    {
        if (model.PreferNorthOnly)
        {
            var northCasts = new List<Cast>();
            BigInteger northCovered = 0;
            double midX = lake.Targets.Average(t => t.Col);
            foreach (var stand in lake.Banks)
            {
                if (!reachable.ContainsKey(stand)) continue;
                double clearancePenalty = grid.TryGet(stand, out var sc) && sc.ClearanceM < grid.Metadata.Spec.MetersPerCell
                    ? 0.80 : 0.0;
                double centerPenalty = Math.Abs(stand.Col - midX) * 0.02;
                foreach (int yaw in new[] { 0, 45, 315 })
                {
                    var bits = model.Covered(stand, yaw, lake.Targets, ct);
                    if (bits.IsZero) continue;
                    northCovered |= bits;
                    double yawPenalty = yaw == 0 ? 0.0 : 0.15;
                    northCasts.Add(new(stand, yaw, bits, Profile.PulseMs / 1000 + clearancePenalty + centerPenalty + yawPenalty));
                }
            }
            // If due-North (0 deg camera) south-bank stands cover all (or nearly all) of this pond,
            // return only those zero-camera-turn stands so FishInland never spins the camera needlessly.
            int total = lake.Targets.Length;
            int coveredCount = 0;
            for (var b = northCovered; !b.IsZero; b &= b - 1) coveredCount++;
            if (northCasts.Count > 0 && coveredCount * 10 >= total * 9)
            {
                foreach (var c in northCasts) yield return c;
                yield break;
            }
        }

        foreach (var stand in lake.Banks)
        {
            if (!reachable.ContainsKey(stand)) continue;
            for (int yaw = 0; yaw < 360; yaw += 45)
            {
                var bits = model.Covered(stand, yaw, lake.Targets, ct);
                if (bits.IsZero) continue;
                double view = CastSectorModel.ViewYawDeg(yaw);
                yield return new(stand, yaw, bits, 2 * Profile.CameraSeconds(view) + Profile.PulseMs / 1000);
            }
        }
    }

    // Estimate graph travel time using the navigation engine's clearance and sweep rules.
    internal Dictionary<CellId, double> Travel(CellId from, HashSet<CellId>? destinations = null)
    {
        var cost = new Dictionary<CellId, double>();
        if (!grid.TryGet(from, out var start) || !GridEdgeBuilder.Walkable(start) ||
            obstacles.Blocked.Contains(from)) return cost;
        var queue = new PriorityQueue<CellId, double>();
        queue.Enqueue(from, 0);
        cost[from] = 0;
        int remaining = destinations?.Count ?? -1;
        while (queue.TryDequeue(out var p, out double seconds))
        {
            ct.ThrowIfCancellationRequested();
            if (seconds > cost[p]) continue;
            if (destinations?.Contains(p) == true && --remaining == 0) break;
            foreach (var edge in grid.EdgesFrom(p))
            {
                if (!_search.Allowed(edge, 0) || !grid.TryGet(edge.To, out var n)) continue;
                if (n.Narrow)
                {
                    if (edge.Kind != EdgeKind.Step) continue;
                    foreach (var next in grid.EdgesFrom(n.Id))
                        if (next.Kind == EdgeKind.Step && next.BearingDeg == edge.BearingDeg &&
                            Math.Sign(next.DeltaM) == Math.Sign(edge.DeltaM) && _search.Allowed(next, 0) &&
                            grid.TryGet(next.To, out var end) && !end.Narrow && !end.StairOnly)
                            Relax(end, Profile.JumpDuration(2, edge.DeltaM > 0));
                }
                else Relax(n, edge.Kind == EdgeKind.Step
                    ? Profile.JumpDuration(1, edge.DeltaM > 0) : edge.LengthM / Profile.Walk);

                void Relax(NavCell to, double duration)
                {
                    double value = seconds + duration + to.RiskSeconds + obstacles.RiskSeconds.GetValueOrDefault(to.Id);
                    if (cost.TryGetValue(to.Id, out var old) && old <= value) return;
                    cost[to.Id] = value;
                    queue.Enqueue(to.Id, value);
                }
            }
        }
        return cost;
    }
}
