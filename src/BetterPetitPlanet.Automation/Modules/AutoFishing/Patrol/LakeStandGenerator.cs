using System.Collections.Immutable;
using System.Numerics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

internal sealed class CastSectorModel(INavGridProvider grid, ObstacleView obstacles, CastSector sector)
{
    private readonly double _scale = grid.Metadata.Spec.MetersPerCell;
    private readonly double _near = sector.RMinM + sector.AimErrorM;
    private readonly double _far = sector.RMaxM - sector.AimErrorM;
    private readonly double _halfAngle = sector.FOVDeg / 2 - sector.HeadingErrorDeg;
    internal bool Live => sector.IsCalibrated;

    private static readonly (int X, int Y)[] Samples =
        [(0, 0), (-1, -1), (1, -1), (1, 1), (-1, 1), (0, -1), (1, 0), (0, 1), (-1, 0)];

    internal static double ViewYawDeg(double bodyYawDeg) =>
        NavMath.Wrap180(90 * Math.Round(NavMath.Wrap360(bodyYawDeg) / 90));

    internal BigInteger Covered(CellId stand, double bodyYawDeg, IReadOnlyList<CellId> targets, CancellationToken ct)
    {
        BigInteger bits = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (Covers(stand, bodyYawDeg, targets[i])) bits |= BigInteger.One << i;
        }
        return bits;
    }

    internal bool Covers(CellId stand, double bodyYawDeg, CellId water)
    {
        if (!grid.TryGet(water, out var target) || (target.Tags & Region.Water) == 0 ||
            (target.Tags & (Region.Waterfall | Region.Ocean | Region.Cliff)) != 0 ||
            obstacles.Blocked.Contains(water)) return false;

        foreach (var (x, y) in Samples.AsSpan(0, Live ? 1 : Samples.Length))
        {
            int dx = 2 * (water.Col - stand.Col) + x, dy = 2 * (water.Row - stand.Row) + y;
            double meters = NavMath.Distance(dx, dy) * .5 * _scale;
            if (meters < _near || meters > _far ||
                Math.Abs(NavMath.Wrap180(NavMath.Bearing(dx, dy) - bodyYawDeg)) > _halfAngle ||
                !ClearRay(stand, dx, dy, target)) return false;
        }
        return true;
    }

    private bool ClearRay(CellId stand, int dx, int dy, NavCell water)
    {
        int x = stand.Col, y = stand.Row, sx = Math.Sign(dx), sy = Math.Sign(dy);
        int width = Math.Abs(dx), height = Math.Abs(dy);
        int nextX = 1, nextY = 1;
        while (nextX < width || nextY < height)
        {
            int crossing = (nextX * height).CompareTo(nextY * width);
            if (crossing == 0 && (Blocked(x + sx, y) || Blocked(x, y + sy))) return false;
            if (crossing <= 0) { x += sx; nextX += 2; }
            if (crossing >= 0) { y += sy; nextY += 2; }
            if (Blocked(x, y)) return false;
        }
        return true;

        bool Blocked(int col, int row)
        {
            var cells = grid.At(col, row);
            if (cells.IsEmpty) return true;
            bool wet = false;
            foreach (var c in cells)
            {
                if (obstacles.Blocked.Contains(c.Id) || (c.Tags & (Region.Cliff | Region.Waterfall)) != 0) return true;
                if ((c.Tags & (Region.Water | Region.Ocean)) != 0)
                {
                    if (Live && (c.Id.Layer != water.Id.Layer || (c.Tags & Region.Ocean) != 0 || c.WaterBodyId != water.WaterBodyId))
                        return true;
                    wet = true;
                    continue;
                }
                if (c.Id.Layer > stand.Layer) return true;
                if (c.Id.Layer < stand.Layer) continue;
                if (!grid.TryGet(stand, out var bank) || c.ElevationM - bank.ElevationM >= .45) return true;
                if (c.StepSeam && (c.Tags & Region.RiverBank) != 0) continue;
                if (c.Surface is Surface.Blocked or Surface.Unknown) return true;
            }
            return Live && !wet && Math.Max(Math.Abs(col - stand.Col), Math.Abs(row - stand.Row)) > 1;
        }
    }
}

internal sealed class LakeStandGenerator(INavGridProvider grid, ObstacleView obstacles, CancellationToken ct)
{
    internal sealed record Lake(int Id, CellId[] Targets, CellId[] Banks);
    internal sealed record Cast(CellId Stand, int Yaw, BigInteger Bits, double TurnSeconds);

    private const double MaxBankRiseM = .45;
    private static readonly (int X, int Y)[] Axes = [(1, 0), (-1, 0), (0, 1), (0, -1)];
    private static readonly MotionProfile Profile = new();
    private readonly TimeCostSearch _search = new(grid, obstacles, RoutePolicy.Default,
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
            var banks = NearbyBanks(body, 2);
            double? surface = body.Min(c => c.WaterSurfaceM);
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

    private HashSet<NavCell> NearbyBanks(List<NavCell> body, int radius)
    {
        var banks = new HashSet<NavCell>();
        foreach (var c in body)
        {
            ct.ThrowIfCancellationRequested();
            for (int y = -radius; y <= radius; y++)
            for (int x = -radius; x <= radius; x++)
            {
                if (x * x + y * y > radius * radius) continue;
                foreach (var n in grid.At(c.Id.Col + x, c.Id.Row + y))
                    if (CoastContour.Dry(n)) banks.Add(n);
            }
        }
        return banks;
    }

    internal IEnumerable<Cast> Casts(Lake lake, CastSectorModel model, Dictionary<CellId, double> reachable)
    {
        var pond = lake.Targets.Select(p => (p.Col, p.Row)).ToHashSet();
        foreach (var stand in lake.Banks)
        {
            if (!reachable.ContainsKey(stand)) continue;
            for (int yaw = 0; yaw < 360; yaw += model.Live ? 90 : 45)
            {
                if (model.Live)
                {
                    var (dx, dy) = NavMath.Unit(yaw);
                    int x = (int)Math.Round(dx), y = (int)Math.Round(dy);
                    if (!pond.Contains((stand.Col + x, stand.Row + y)) &&
                        !pond.Contains((stand.Col + 2 * x, stand.Row + 2 * y))) continue;
                }
                var bits = model.Covered(stand, yaw, lake.Targets, ct);
                if (bits.IsZero) continue;
                double view = CastSectorModel.ViewYawDeg(yaw);
                double occlusionPenalty = model.Live && HasRearCliffOcclusion(stand, yaw) ? 12.0 : 0.0;
                double adjacentPondPenalty = model.Live && HasAdjacentOtherPond(stand, yaw, lake.Id) ? 1.5 : 0.0;
                double offCenterPenalty = model.Live && !HasFlankingTargetWater(stand, yaw, pond) ? 0.6 : 0.0;
                yield return new(stand, yaw, bits,
                    2 * Profile.CameraSeconds(view) + Profile.PulseMs / 1000 + occlusionPenalty + adjacentPondPenalty + offCenterPenalty);
            }
        }
    }

    private static bool HasFlankingTargetWater(CellId stand, int yaw, HashSet<(int Col, int Row)> pond)
    {
        var (dx, dy) = NavMath.Unit(yaw);
        int fx = (int)Math.Round(dx), fy = (int)Math.Round(dy);
        int lx = -fy, ly = fx;
        int depth = pond.Contains((stand.Col + fx, stand.Row + fy)) ? 1 : 2;
        int cx = stand.Col + fx * depth, cy = stand.Row + fy * depth;
        return pond.Contains((cx + lx, cy + ly)) && pond.Contains((cx - lx, cy - ly));
    }

    private bool HasAdjacentOtherPond(CellId stand, int yaw, int targetLakeId)
    {
        var (dx, dy) = NavMath.Unit(yaw);
        for (int r = -2; r <= 2; r++)
        for (int c = -2; c <= 2; c++)
        {
            if (c == 0 && r == 0) continue;
            if (c * dx + r * dy < -0.5) continue;
            foreach (var cell in grid.At(stand.Col + c, stand.Row + r))
                if ((cell.Tags & Region.Water) != 0 && cell.WaterBodyId is int id && id != targetLakeId)
                    return true;
        }
        return false;
    }

    private bool HasRearCliffOcclusion(CellId stand, int yaw)
    {
        if (!grid.TryGet(stand, out var bank) || bank.ElevationM is not double baseElev) return false;
        var (dx, dy) = NavMath.Unit(yaw);
        int bx = -(int)Math.Round(dx), by = -(int)Math.Round(dy);
        for (int step = 1; step <= 2; step++)
        {
            foreach (var c in grid.At(stand.Col + bx * step, stand.Row + by * step))
            {
                if ((c.Tags & Region.Cliff) != 0 && (c.Id.Layer > stand.Layer || c.ElevationM > baseElev + MaxBankRiseM))
                    return true;
                if (c.Id.Layer > stand.Layer && c.ElevationM > baseElev + MaxBankRiseM)
                    return true;
            }
        }
        return false;
    }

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
