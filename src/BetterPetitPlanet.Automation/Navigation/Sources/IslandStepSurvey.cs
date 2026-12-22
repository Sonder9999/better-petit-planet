using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using CacheNavGrid = BetterPetitPlanet.Automation.IslandCache.NavGrid;

namespace BetterPetitPlanet.Automation.Navigation.Sources;

internal readonly record struct IslandSample(
    CellId Id,
    double? Height,
    ushort Flag,
    double Coverage,
    double? Second,
    Region Tags,
    double SoftCost = 0,
    bool Hard = false,
    bool NoLanding = false,
    bool Seam = false,
    bool Narrow = false,
    bool StairOnly = false,
    int? BankLayer = null,
    double? WaterSurface = null,
    bool SupportedPerimeter = false);

internal sealed class IslandStepSurvey(List<IslandSample> samples, GridSpec spec, CacheNavGrid nav)
{
    private static readonly (int X, int Y)[] Directions = [(0, -1), (1, 0), (0, 1), (-1, 0)];
    private readonly Dictionary<CellId, CellId> _strips = [];

    private IslandSample At(CellId p, int x, int y) =>
        (uint)(p.Col + x) < spec.Width && (uint)(p.Row + y) < spec.Height
            ? samples[(p.Row + y) * spec.Width + p.Col + x]
            : default;

    private static bool Landing(IslandSample s) => !s.Hard && !s.NoLanding && !s.Seam && !s.StairOnly &&
        s.Height.HasValue && s.Coverage is >= .75 and <= 1 && s.Second is >= .35f and <= 1 &&
        s.Flag is 0 or 1 or 8 or 16 &&
        (s.Tags & (Region.Water | Region.Waterfall | Region.Ocean | Region.Cliff | Region.Dock)) == 0;

    private static bool Level(IslandSample a, IslandSample b) => Landing(b) && a.Id.Layer == b.Id.Layer &&
        Math.Abs(a.Height!.Value - b.Height!.Value) <= .10;

    private static bool Apron(IslandSample s) => s.Seam && !s.Hard &&
        s.Coverage is >= .40f and <= 1 && s.Second is >= .25f and <= 1;

    public void AddSingleAndTerraceSteps(List<GridLink> links)
    {
        var existing = links.Select(l => (l.From, l.To)).ToHashSet();

        // 1. Survey single-tier steps across 1-cell ledges or 2-cell seam ledges.
        for (int i = 0; i < samples.Count; i++)
        {
            var a = samples[i];
            if (!Landing(a)) continue;
            foreach (var (x, y) in Directions)
            {
                foreach (int span in new[] { 1, 2 })
                {
                    var b = At(a.Id, x * span, y * span);
                    if (!Landing(b)) continue;
                    int dLayer = b.Id.Layer - a.Id.Layer;
                    if (Math.Abs(dLayer) != 1) continue;
                    double delta = b.Height!.Value - a.Height!.Value;
                    if (Math.Abs(delta) is < .57 or > .62 || Math.Sign(delta) != dLayer) continue;
                    if (span == 2)
                    {
                        var mid = At(a.Id, x, y);
                        if (!mid.Seam || mid.Hard) continue;
                    }
                    if (!Level(a, At(a.Id, -x, -y)) || !Level(b, At(b.Id, x, y))) continue;
                    if (existing.Add((a.Id, b.Id)))
                        links.Add(new(a.Id, b.Id, EdgeKind.Step, "step"));
                }
            }
        }

        // 2. Survey aligned three-level narrow terraces.
        for (int i = 0; i < samples.Count; i++)
        {
            var mid = samples[i];
            if (!Landing(mid) || mid.Id.Layer < 1) continue;
            foreach (var (x, y) in Directions)
            {
                var lower = At(mid.Id, -x, -y);
                var upper = At(mid.Id, x, y);
                if (!Apron(lower) || !Apron(upper)) continue;
                var start = At(mid.Id, -2 * x, -2 * y);
                var end = At(mid.Id, 2 * x, 2 * y);
                if (!Landing(start) || !Landing(end) || start.Narrow || end.Narrow ||
                    mid.Id.Layer - start.Id.Layer != 1 || end.Id.Layer - mid.Id.Layer != 1 ||
                    mid.Height - start.Height is < .57 or > .62 || end.Height - mid.Height is < .57 or > .62 ||
                    mid.Height - lower.Height is < -.10 or > .31 || upper.Height - mid.Height is < -.10 or > .62 ||
                    !Level(start, At(mid.Id, -3 * x, -3 * y)) || !Level(end, At(mid.Id, 3 * x, 3 * y))) continue;

                var left = At(mid.Id, y, -x);
                var right = At(mid.Id, -y, x);
                bool l = Level(mid, left), r = Level(mid, right);
                if (!l && !r) continue;
                if (!l || !r)
                {
                    var side = l ? right : left;
                    if (!Apron(side) || side.Id.Layer != mid.Id.Layer ||
                        Math.Abs(side.Height!.Value - mid.Height!.Value) > .31 ||
                        !HasInnerStrip(mid.Id, side.Id)) continue;
                    _strips[side.Id] = mid.Id;
                }
                samples[i] = mid with { Narrow = true };
                Connect(start.Id, mid.Id);
                Connect(mid.Id, end.Id);
                Connect(end.Id, mid.Id);
                Connect(mid.Id, start.Id);
                break;
            }
        }

        void Connect(CellId a, CellId b)
        {
            if (existing.Add((a, b))) links.Add(new(a, b, EdgeKind.Step, "terrace"));
        }
    }

    private bool HasInnerStrip(CellId center, CellId neighbor)
    {
        int k = nav.SubcellScale;
        if (k <= 0 || nav.SubcellColliderMap is not { } sub) return false;
        int x = center.Col - neighbor.Col, y = center.Row - neighbor.Row;
        for (int j = 0; j < k; j++)
        {
            int u = x == 0 ? j : x > 0 ? k - 1 : 0;
            int v = y == 0 ? j : y > 0 ? k - 1 : 0;
            if (sub[neighbor.Row * k + v, neighbor.Col * k + u] != 0) return false;
        }
        return true;
    }

    public void MeasureEdges(Dictionary<CellId, NavCell> cells, IEnumerable<GridLink> candidates)
    {
        foreach (var (strip, mid) in _strips)
            cells[strip] = cells[strip] with { SupportsTerrace = mid };

        var steps = candidates.Where(l => l.Kind == EdgeKind.Step &&
            GridEdgeBuilder.TrySpecial(cells, spec, l, out _)).ToHashSet();
        foreach (var s in samples)
        {
            if (!Landing(s) || s.Coverage < 1 || s.Second < 1) continue;
            var cell = cells[s.Id];
            if (cell.ClearanceM > spec.MetersPerCell / 2) continue;
            bool supported = true;
            foreach (var (x, y) in Directions)
            {
                var side = At(s.Id, x, y);
                if (Level(s, side)) continue;
                if (!side.Seam || !HasInnerStrip(s.Id, side.Id) ||
                    Math.Abs(s.Height!.Value - side.Height!.Value) > .31)
                {
                    supported = false;
                    break;
                }
            }
            if (supported && nav.SubcellScale > 0)
                cells[s.Id] = cell with { ClearanceM = spec.MetersPerCell * (.5 + 1d / nav.SubcellScale) + .13 };
        }
        foreach (var step in steps)
        {
            int x = Math.Sign(step.To.Row - step.From.Row), y = Math.Sign(step.From.Col - step.To.Col);
            bool Parallel(int sign) => steps.Contains(step with
            {
                From = At(step.From, sign * x, sign * y).Id,
                To = At(step.To, sign * x, sign * y).Id
            });
            if (!Parallel(1) || !Parallel(-1)) continue;
            Widen(step.From);
            Widen(step.To);
        }

        void Widen(CellId id)
        {
            var c = cells[id];
            cells[id] = c with { ClearanceM = Math.Max(c.ClearanceM, spec.MetersPerCell * 1.5) };
        }
    }
}
