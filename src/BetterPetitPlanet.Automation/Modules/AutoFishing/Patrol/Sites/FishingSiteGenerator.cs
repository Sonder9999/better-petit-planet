using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;

internal sealed class FishingSiteGenerator(FishingTourConfig config, MotionProfile profile)
{
    internal FishingSites Generate(INavGridProvider grid, ObstacleView obstacles, CellId start,
        CancellationToken ct, IReadOnlySet<CellId>? reachable = null)
    {
        ct.ThrowIfCancellationRequested();
        if (grid.Metadata.Key != obstacles.Map) throw new NavPlanException("StaleRequest", start, "obstacles");
        var lakeGenerator = new LakeStandGenerator(grid, obstacles, ct);
        var lakes = lakeGenerator.Lakes(config.BankRadiusCells);
        reachable ??= lakeGenerator.Travel(start).Keys.ToHashSet();
        var views = new ViewCostTable(config, profile);
        double scale = grid.Metadata.Spec.MetersPerCell;
        double reach = config.CastReachM + config.SidestepReachCells * scale;
        var sector = CastSector.InlandLive with { RMaxM = reach, AimErrorM = 0 };
        var model = new CastSectorModel(grid, obstacles, sector, crossPond: true);
        var targets = ImmutableArray.CreateBuilder<CellId>();
        var byPosition = new Dictionary<(int, int), List<(int Index, double Height)>>();
        var masks = new List<(int Body, int Count, BigInteger Mask)>();
        BigInteger unknown = 0, inRange = 0, level = 0, visible = 0, accessible = 0;
        foreach (var lake in lakes)
        {
            int first = targets.Count;
            double? low = lake.Banks.Select(id => grid.TryGet(id, out var c) ? c.ElevationM : null).Min();
            foreach (var id in lake.Targets)
            {
                ct.ThrowIfCancellationRequested();
                int index = targets.Count;
                targets.Add(id);
                grid.TryGet(id, out var water);
                double? surface = water.WaterSurfaceM ?? water.BankLayer * grid.Metadata.Spec.LevelMeters ?? low;
                if (surface is null || water.Surface == Surface.Unknown && water.WaterSurfaceM is null && water.BankLayer is null)
                {
                    unknown |= BigInteger.One << index;
                    continue;
                }
                var key = (id.Col, id.Row);
                if (!byPosition.TryGetValue(key, out var list)) byPosition[key] = list = [];
                list.Add((index, surface.Value));
            }
            masks.Add((lake.Id, lake.Targets.Length, ((BigInteger.One << lake.Targets.Length) - 1) << first));
        }

        var points = new List<FishingSpot>();
        int radius = (int)Math.Ceiling(reach / scale);
        foreach (var stand in lakes.SelectMany(l => l.Banks).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            grid.TryGet(stand, out var bank);
            bool canVisit = reachable.Contains(stand);
            var bits = new BigInteger[4];
            for (int y = -radius; y <= radius; y++)
            for (int x = -radius; x <= radius; x++)
            {
                if (!byPosition.TryGetValue((stand.Col + x, stand.Row + y), out var cells) ||
                    NavMath.Distance(x, y) * scale > reach) continue;
                // The calibrated sector is narrower than a quadrant. Only the nearest of four headings can hit.
                int direction = (int)Math.Round(NavMath.Bearing(x, y) / 90) % 4;
                foreach (var (index, surface) in cells)
                {
                    var bit = BigInteger.One << index;
                    inRange |= bit;
                    if (bank.ElevationM - surface > config.MaxCastDropM) continue;
                    level |= bit;
                    if (!model.Covers(stand, direction * 90, targets[index])) continue;
                    visible |= bit;
                    if (!canVisit) continue;
                    bits[direction] |= bit;
                    accessible |= bit;
                }
            }
            for (int i = 0; i < bits.Length; i++)
            {
                if (bits[i].IsZero) continue;
                int yaw = i * 90;
                double penalty = lakeGenerator.HasRearCliffOcclusion(stand, yaw) ? config.RearCliffPenaltySec : 0;
                points.Add(new(FishingSpot.Key(grid.Metadata.Key, stand, yaw), SpotKind.Point, stand, [], yaw,
                    views.View(yaw), [.. masks.Where(m => !(m.Mask & bits[i]).IsZero).Select(m => m.Body)],
                    bits[i], config.StopOverheadSec, penalty));
            }
        }
        var sweeps = new SweepSegmentBuilder(config, profile).Build(grid, obstacles, lakes, points, ct);
        var bodies = masks.Select(m => new WaterBody(m.Body, m.Mask, m.Count, m.Mask & unknown,
            m.Mask & ((visible & ~accessible) | (~inRange & ~unknown)), m.Mask & inRange & ~level, m.Mask & level & ~visible));
        return new([.. points, .. sweeps], [.. bodies], targets.ToImmutable());
    }
}
