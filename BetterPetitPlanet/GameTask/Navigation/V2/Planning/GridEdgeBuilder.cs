using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

/// <summary>Directed, surveyed connections. Ordinary neighbors are derived from terrain.</summary>
public sealed record GridLink(CellId From, CellId To, EdgeKind Kind, string EvidenceId);

public static class GridEdgeBuilder
{
    private const Region Unsafe = Region.Water | Region.Ocean | Region.Waterfall | Region.Cliff;
    private static readonly (int X, int Y)[] Axes = [(0,-1), (1,0), (0,1), (-1,0)];

    public static bool Walkable(NavCell c) =>
        c.Surface is Surface.Clear or Surface.Buffer or Surface.SupportedEdge &&
        c.ElevationM is double h && double.IsFinite(h) && !c.StepSeam &&
        (c.Tags & Unsafe) == (c.StairOnly ? c.Tags & Region.Cliff : Region.None);

    public static INavGridProvider Build(MapMetadata metadata, IEnumerable<NavCell> cells,
        IEnumerable<GridLink> links, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Validate(metadata);
        var spec = metadata.Spec;
        var index = new Dictionary<CellId, NavCell>();
        foreach (var c in cells)
        {
            ct.ThrowIfCancellationRequested();
            if ((uint)c.Id.Col >= spec.Width || (uint)c.Id.Row >= spec.Height || !index.TryAdd(c.Id, c) ||
                !Enum.IsDefined(c.Surface) || ((int)c.Tags & ~4095) != 0 ||
                !Finite(c.ElevationM) || !Finite(c.WaterSurfaceM) ||
                !NonNegative(c.ClearanceM) || !NonNegative(c.RiskSeconds) ||
                c.Surface == Surface.Buffer && c.RiskSeconds <= 0 ||
                c.StepSeam && (c.Surface != Surface.Blocked || c.ElevationM is null || (c.Tags & Unsafe) != 0) ||
                c.SupportsTerrace.HasValue && !c.StepSeam ||
                c.Surface is Surface.Clear or Surface.Buffer or Surface.SupportedEdge && !Walkable(c))
                throw new InvalidDataException($"Invalid or duplicate cell {c.Id}");
        }
        if (index.Count == 0) throw new InvalidDataException("Empty grid.");
        var annotations = links.OrderBy(l => l.From.Row).ThenBy(l => l.From.Col).ThenBy(l => l.From.Layer)
            .ThenBy(l => l.To.Row).ThenBy(l => l.To.Col).ThenBy(l => l.To.Layer).ToArray();
        var directed = new HashSet<(CellId, CellId)>();
        var edges = new Dictionary<CellId, List<NavEdge>>();
        foreach (var link in annotations)
        {
            if (string.IsNullOrWhiteSpace(link.EvidenceId) || !directed.Add((link.From, link.To)) ||
                !TrySpecial(index, spec, link, out var edge))
                throw new InvalidDataException($"Invalid connection {link}");
            Add(edge);
        }

        var ordered = index.Values.OrderBy(c => c.Id.Row).ThenBy(c => c.Id.Col).ThenBy(c => c.Id.Layer).ToArray();
        foreach (var a in ordered)
        {
            ct.ThrowIfCancellationRequested();
            if (!Ordinary(a)) continue;
            foreach (var (dx, dy) in Axes)
            {
                var b = index.GetValueOrDefault(Offset(a.Id, dx, dy));
                if (Ground(a, b))
                    Add(Create(a, b, EdgeKind.Ground, spec, [], "ground"));
                var side = index.GetValueOrDefault(Offset(a.Id, -dy, dx));
                var diag = index.GetValueOrDefault(Offset(a.Id, dx - dy, dy + dx));
                if (Ground(a, diag) && Ground(a, b) && Ground(a, side) && Ground(side, diag) && Ground(b, diag))
                    Add(Create(a, diag, EdgeKind.Ground, spec, [b, side], "diagonal"));
            }
        }

        // The declared revision alone is insufficient when annotations or transforms change.
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { metadata, ordered, annotations }));
        var key = metadata.Key with { Revision = Convert.ToHexString(digest) };
        return new Snapshot(metadata with { Key = key }, index, ordered, edges);

        bool Ground(NavCell a, NavCell b) => Ordinary(a) && Ordinary(b) && a.Id.Layer == b.Id.Layer &&
            Math.Abs(a.ElevationM!.Value - b.ElevationM!.Value) <= .20 &&
            !directed.Contains((a.Id, b.Id)) && !directed.Contains((b.Id, a.Id));

        void Add(NavEdge edge)
        {
            if (!edges.TryGetValue(edge.From, out var list)) edges[edge.From] = list = [];
            list.Add(edge);
        }
    }

    internal static bool NonNegative(double d) => double.IsFinite(d) && d >= 0;
    private static bool Finite(double? d) => d is null || double.IsFinite(d.Value);
    private static bool Ordinary(NavCell c) => Walkable(c) && !c.StairOnly && !c.Narrow;
    private static CellId Offset(CellId p, int dx, int dy) => new(p.Col + dx, p.Row + dy, p.Layer);

    private static void Validate(MapMetadata m)
    {
        if (string.IsNullOrWhiteSpace(m.Key.Id) || string.IsNullOrWhiteSpace(m.Key.Revision) ||
            m.Spec is not { Width: > 0, Height: > 0, MetersPerCell: > 0, LevelMeters: > 0, NorthYawDeg: 0 } ||
            !double.IsFinite(m.Spec.MetersPerCell * Math.Max(m.Spec.Width, m.Spec.Height) * 2) ||
            !double.IsFinite(m.Spec.LevelMeters) || m.Landmarks.IsDefault)
            throw new InvalidDataException("Invalid map metadata.");
        if (m.Atlas is { } atlas && (string.IsNullOrWhiteSpace(atlas.AssetId) ||
            atlas.AssetId.IndexOfAny(['/', '\\', ':']) >= 0 || atlas.Digest is not { Length: 64 } ||
            !atlas.Digest.All(Uri.IsHexDigit) || !double.IsFinite(atlas.PixelsPerCell) || atlas.PixelsPerCell <= 0 ||
            !Finite(atlas.GridAtPixelZero.Col) || !Finite(atlas.GridAtPixelZero.Row) || !Finite(atlas.RotationDeg)))
            throw new InvalidDataException("Invalid atlas.");
        foreach (var a in m.Entrance is null ? m.Landmarks : m.Landmarks.Add(m.Entrance))
        {
            if (a is null || string.IsNullOrWhiteSpace(a.Id) || !NonNegative(a.ErrorCells) ||
                !Finite(a.CameraYawDeg) || !Finite(a.BodyYawDeg)) throw new InvalidDataException("Invalid anchor.");
            NavMath.Round(a.Point, a.Layer, m.Spec);
        }
    }

    internal static bool TrySpecial(IReadOnlyDictionary<CellId, NavCell> cells, GridSpec spec,
        GridLink link, out NavEdge edge)
    {
        edge = null!;
        if (!cells.TryGetValue(link.From, out var a) || !cells.TryGetValue(link.To, out var b) ||
            !Walkable(a) || !Walkable(b)) return false;
        int dx = b.Id.Col - a.Id.Col, dy = b.Id.Row - a.Id.Row;
        if ((dx == 0) == (dy == 0)) return false;
        int span = Math.Abs(dx + dy);
        double delta = b.ElevationM!.Value - a.ElevationM!.Value;
        long layers = (long)b.Id.Layer - a.Id.Layer;
        var sweep = new List<NavCell>();
        if (link.Kind == EdgeKind.Step)
        {
            if (span > 2 || Math.Abs(delta) is < .57 or > .62 || Math.Sign(delta) != layers ||
                Math.Abs(Math.Abs(delta) - spec.LevelMeters) > .030001 ||
                a.NoLanding || b.NoLanding || a.StairOnly || b.StairOnly) return false;
            dx = Math.Sign(dx);
            dy = Math.Sign(dy);
            if (span == 2 && !Seam(Offset(a.Id, dx, dy), b.Id.Layer)) return false;
            if (!Support(a, -dx, -dy) || !Support(b, dx, dy)) return false;
        }
        else if (span != 1 || link.Kind is not (EdgeKind.Stair or EdgeKind.Ramp) ||
                 link.Kind == EdgeKind.Ramp && (layers != 0 || a.StairOnly || b.StairOnly || Math.Abs(delta) > .20) ||
                 Math.Abs(layers) > 1 || Math.Abs(delta) > .62 || layers != 0 && Math.Sign(delta) != layers ||
                 a.Narrow || b.Narrow) return false;

        edge = Create(a, b, link.Kind, spec, sweep, link.EvidenceId);
        return true;

        bool Seam(CellId id, int other)
        {
            if (!cells.TryGetValue(id, out var c) && !cells.TryGetValue(id with { Layer = other }, out c)) return false;
            if (!c.StepSeam) return false;
            sweep.Add(c);
            return true;
        }

        bool Support(NavCell end, int x, int y)
        {
            var back = Offset(end.Id, x, y);
            if (!end.Narrow) return Level(back);
            // A narrow terrace needs both side supports and an observed dry apron.
            var left = Offset(end.Id, y, -x);
            var right = Offset(end.Id, -y, x);
            bool fullLeft = Level(left), fullRight = Level(right);
            if (!fullLeft && !fullRight || !fullLeft && !Strip(left) || !fullRight && !Strip(right)) return false;
            int direction = end.Id == b.Id ? Math.Sign(delta) : -Math.Sign(delta);
            int nextLayer = end.Id.Layer + direction;
            if (!cells.TryGetValue(back, out var apron) &&
                !cells.TryGetValue(back with { Layer = nextLayer }, out apron)) return false;
            if (!apron.StepSeam) return false;
            double rise = apron.ElevationM!.Value - end.ElevationM!.Value;
            if (rise is < -.31 or > .10 || apron.Id.Layer != end.Id.Layer)
            {
                var next = Offset(back, x, y) with { Layer = nextLayer };
                if (rise * direction is < 0 or > .62 || !cells.TryGetValue(next, out var landing) ||
                    !Walkable(landing) || landing.NoLanding || landing.StairOnly || landing.Narrow ||
                    (landing.ElevationM - end.ElevationM) * direction is < .57 or > .62) return false;
            }
            sweep.Add(apron);
            return true;

            bool Strip(CellId p)
            {
                if (!cells.TryGetValue(p, out var c) || !c.StepSeam || c.SupportsTerrace != end.Id ||
                    Math.Abs(c.ElevationM!.Value - end.ElevationM!.Value) > .31) return false;
                sweep.Add(c);
                return true;
            }

            bool Level(CellId p)
            {
                if (!cells.TryGetValue(p, out var c) || !Walkable(c) || c.NoLanding || c.StairOnly ||
                    Math.Abs(c.ElevationM!.Value - end.ElevationM!.Value) > .10) return false;
                sweep.Add(c);
                return true;
            }
        }
    }

    private static NavEdge Create(NavCell a, NavCell b, EdgeKind kind, GridSpec spec,
        List<NavCell> swept, string evidence)
    {
        int x = b.Id.Col - a.Id.Col, y = b.Id.Row - a.Id.Row;
        double clearance = Math.Min(a.ClearanceM, b.ClearanceM);
        foreach (var c in swept)
            if (!c.StepSeam) clearance = Math.Min(clearance, c.ClearanceM);
        return new(a.Id, b.Id, kind, spec.MetersPerCell * NavMath.Distance(x, y),
            b.ElevationM!.Value - a.ElevationM!.Value, NavMath.Bearing(x, y), clearance,
            [.. swept.Select(c => c.Id)], evidence);
    }

    private sealed class Snapshot : INavGridProvider
    {
        private readonly FrozenDictionary<CellId, NavCell> _cells;
        private readonly FrozenDictionary<(int, int), ImmutableArray<NavCell>> _at;
        private readonly FrozenDictionary<CellId, ImmutableArray<NavEdge>> _edges;
        public MapMetadata Metadata { get; }
        public IEnumerable<NavCell> Cells { get; }

        public Snapshot(MapMetadata metadata, Dictionary<CellId, NavCell> cells, NavCell[] ordered,
            Dictionary<CellId, List<NavEdge>> edges)
        {
            Metadata = metadata;
            Cells = ordered.ToImmutableArray();
            _cells = cells.ToFrozenDictionary();
            _at = ordered.GroupBy(c => (c.Id.Col, c.Id.Row)).ToFrozenDictionary(g => g.Key, g => g.ToImmutableArray());
            _edges = edges.ToFrozenDictionary(p => p.Key, p => p.Value.ToImmutableArray());
        }

        public bool TryGet(CellId id, out NavCell cell) => _cells.TryGetValue(id, out cell);
        public ImmutableArray<NavCell> At(int col, int row) => _at.GetValueOrDefault((col, row), []);
        public ImmutableArray<NavEdge> EdgesFrom(CellId from) => _edges.GetValueOrDefault(from, []);
    }
}
