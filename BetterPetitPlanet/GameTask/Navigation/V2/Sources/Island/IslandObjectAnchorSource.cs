using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Trees;
using Cache = BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

/// <summary>Extract physical cores from the same dual-surface raster used by navigation.</summary>
public sealed class IslandObjectAnchorSource(IslandCacheNavMapSource? source = null) : IObjectAnchorSource
{
    public ImmutableArray<TreeCandidate> FindCandidates(MapKey map, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // The public revision also covers terrain, links and registration, not just the raw files.
            var (grid, evidence) = (source ?? new()).LoadWithEvidence(map.Id, ct);
            if (grid.Metadata.Key != map || evidence.Nav is not { } nav ||
                evidence.Perception is not { } perception) return [];
            return Extract(grid, nav, perception, ct);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ct.ThrowIfCancellationRequested();
            Trace.TraceWarning("Island object evidence unavailable: {0}", ex.Message);
            return [];
        }
    }

    private static readonly (int X, int Y)[] Axes = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    internal static ImmutableArray<TreeCandidate> Extract(INavGridProvider grid, Cache.NavGrid nav,
        Cache.RichCachePerception perception, CancellationToken ct)
    {
        if (nav.SubcellColliderMap is not { } sub || nav.Surface1Coverage is not { } second ||
            nav.SubcellScale <= 0) return [];
        int scale = nav.SubcellScale;
        int w = grid.Metadata.Spec.Width, h = grid.Metadata.Spec.Height;
        var result = ImmutableArray.CreateBuilder<TreeCandidate>();
        var seen = new bool[h, w];
        var queue = new Queue<(int X, int Y)>();
        var core = new List<(int X, int Y)>();

        // Coalesce slices within one cell. Across a cell boundary require actual
        // four-connected hard subcells: two partial holes may have a free gap.
        // Traverse before applying terrain masks to avoid splitting buildings.
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            ct.ThrowIfCancellationRequested();
            if (seen[y, x] || nav.Coverage[y, x] >= 1 || !HasHole(x, y)) continue;
            seen[y, x] = true;
            queue.Enqueue((x, y));
            core.Clear();
            while (queue.TryDequeue(out var p))
            {
                ct.ThrowIfCancellationRequested();
                if (core.Count <= 6) core.Add(p);
                foreach (var (dx, dy) in Axes)
                {
                    int nx = p.X + dx, ny = p.Y + dy;
                    if ((uint)nx >= w || (uint)ny >= h || seen[ny, nx]) continue;
                    for (int k = 0; k < scale; k++)
                    {
                        int i = p.X * scale + (dx == 0 ? k : dx < 0 ? 0 : scale - 1);
                        int j = p.Y * scale + (dy == 0 ? k : dy < 0 ? 0 : scale - 1);
                        if (sub[j, i] != 2 || sub[j + dy, i + dx] != 2) continue;
                        seen[ny, nx] = true;
                        queue.Enqueue((nx, ny));
                        break;
                    }
                }
            }
            if (core.Count <= 6 && Measure() is { } tree) result.Add(tree);
        }
        return result.ToImmutable();

        bool HasHole(int x, int y)
        {
            for (int j = y * scale; j < (y + 1) * scale; j++)
            for (int i = x * scale; i < (x + 1) * scale; i++)
                if (sub[j, i] == 2) return true;
            return false;
        }

        TreeCandidate? Measure()
        {
            const Region excluded = Region.Water | Region.Ocean | Region.Shoal | Region.Waterfall |
                                    Region.Cliff | Region.Dock | Region.Crop;
            int count = 0;
            double sx = 0, sy = 0;
            var margin = new HashSet<(int X, int Y)>();
            var surround = new HashSet<(int X, int Y)>();
            foreach (var (x, y) in core)
            {
                if (x == 0 || y == 0 || x + 1 == w || y + 1 == h ||
                    perception.Flowers[y, x]) return null;
                surround.Add((x, y));
                foreach (var (dx, dy) in Axes) surround.Add((x + dx, y + dy));
                for (int j = y * scale; j < (y + 1) * scale; j++)
                for (int i = x * scale; i < (x + 1) * scale; i++)
                {
                    if (sub[j, i] != 2) continue;
                    count++;
                    sx += i + .5;
                    sy += j + .5;
                    foreach (var (dx, dy) in Axes)
                        if (sub[j + dy, i + dx] == 1) margin.Add((i + dx, j + dy));
                }
            }

            int? layer = null;
            double delta = 0, low = double.PositiveInfinity, high = double.NegativeInfinity;
            int support = 0;
            foreach (var (x, y) in surround)
            {
                var cells = grid.At(x, y);
                if (cells.Length != 1) return null;
                var cell = cells[0];
                if ((cell.Tags & excluded) != 0 || cell.StepSeam || cell.StairOnly || cell.Narrow ||
                    perception.InlandWater[y, x]) return null;
                delta += Math.Max(0, nav.Coverage[y, x] - second[y, x]);
                // A fully cut-out cell may have no elevation. Infer its layer from the dry rim.
                if (core.Contains((x, y)) || !GridEdgeBuilder.Walkable(cell)) continue;
                if (layer.HasValue && layer != cell.Id.Layer) return null;
                layer = cell.Id.Layer;
                support++;
                low = Math.Min(low, cell.ElevationM!.Value);
                high = Math.Max(high, cell.ElevationM.Value);
            }
            if (layer is not int level || support < 3 || high - low > .20 ||
                count < 2 || !(delta > .02) || margin.Count == 0 && delta < .08) return null;

            var trunk = new GridPoint(sx / count / scale - .5, sy / count / scale - .5);
            var footprint = core.Select(p => new CellId(p.X, p.Y, level)).ToImmutableArray();
            string id = $"{grid.Metadata.Key.Id}/{level}/{core[0].X}/{core[0].Y}";
            string evidenceId = FormattableString.Invariant(
                $"{grid.Metadata.Key.Revision}/{id}/core={count}/rim={margin.Count}/delta={delta:F3}");
            double confidence = .45 + .15 * Math.Min(1, delta) + .1 * Math.Min(1, margin.Count / 8d);
            return new(id, trunk, level, footprint, confidence, evidenceId);
        }
    }
}
