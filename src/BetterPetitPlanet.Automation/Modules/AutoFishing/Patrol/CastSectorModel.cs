using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

internal sealed class CastSectorModel(INavGridProvider grid, ObstacleView obstacles, CastSector sector,
    bool crossPond = false)
{
    private readonly double _scale = grid.Metadata.Spec.MetersPerCell;
    private readonly double _near = sector.RMinM + sector.AimErrorM;
    private readonly double _far = sector.RMaxM - sector.AimErrorM;
    private readonly double _halfAngle = sector.FOVDeg / 2 - sector.HeadingErrorDeg;
    internal bool Live => sector.IsCalibrated;

    // Half-cell units keep corner ties exact, including on diagonal rays.
    private static readonly (int X, int Y)[] Samples =
        [(0, 0), (-1, -1), (1, -1), (1, 1), (-1, 1), (0, -1), (1, 0), (0, 1), (-1, 0)];

    internal static double ViewYawDeg(double bodyYawDeg) =>
        NavMath.Wrap180(90 * Math.Round(NavMath.Wrap360(bodyYawDeg) / 90));

    internal BigInteger Covered(CellId stand, double bodyYawDeg, IReadOnlyList<CellId> targets,
        CancellationToken ct)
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

        // Live stops aim at a detected center, not every corner of the grid cell.
        // Legacy limits the ray to one pond beyond the bank lip. SpotTour also permits adjacent ponds.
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

    // Visit every crossed square, including both sides of an interior corner.
    // A boundary sample ends at the edge and never enters the square beyond it.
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
                if (obstacles.Blocked.Contains(c.Id) ||
                    (c.Tags & (Region.Cliff | Region.Waterfall)) != 0) return true;
                // Water and surveyed low bank lips forbid walking, not casting.
                if ((c.Tags & (Region.Water | Region.Ocean)) != 0)
                {
                    if (Live && (c.Id.Layer != water.Id.Layer || (c.Tags & Region.Ocean) != 0 ||
                        !crossPond && c.WaterBodyId != water.WaterBodyId)) return true;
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
