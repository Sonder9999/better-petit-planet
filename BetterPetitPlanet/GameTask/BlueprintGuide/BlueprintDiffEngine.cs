using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.BlueprintGuide;

/// <summary>
/// Pure directional diff engine and connected-component zone partitioner
/// comparing a target PetitMaker v3 blueprint against the live island cache.
/// </summary>
public static class BlueprintDiffEngine
{
    public static BlueprintDiffResult ComputeDiff(BlueprintGrid target, BlueprintGrid? live)
    {
        int w = target.Width;
        int h = target.Height;
        var cells = new DiffCell[h, w];
        bool hasLive = live is not null && live.Width == w && live.Height == h;

        int totalTargetFeatures = 0;
        int completedTargetFeatures = 0;
        int tooLow = 0, tooHigh = 0, missingWater = 0, extraWater = 0, waterMismatch = 0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                var t = target.Cells[y, x];
                var l = hasLive ? live!.Cells[y, x] : new BlueprintCell(0, 0, t.IsBuildable);

                bool isPlaza = target.PlazaRect is { } pr && pr.Contains(x, y);
                bool buildable = t.IsBuildable && (!hasLive || l.IsBuildable || !t.IsGround);
                if (!buildable || isPlaza)
                {
                    cells[y, x] = new DiffCell(DiffCellKind.OutOfBounds, 0, l, t, 0);
                    continue;
                }

                bool isTargetFeature = !t.IsGround;
                if (isTargetFeature) totalTargetFeatures++;

                DiffCellKind kind;
                sbyte delta = 0;

                if (t.IsWater && l.IsWater)
                {
                    if (t.Elevation == l.Elevation)
                    {
                        kind = DiffCellKind.AlignedFeature;
                        completedTargetFeatures++;
                    }
                    else
                    {
                        kind = DiffCellKind.WaterElevationMismatch;
                        delta = (sbyte)Math.Clamp(t.Elevation - l.Elevation, -9, 9);
                        waterMismatch++;
                    }
                }
                else if (t.IsWater && !l.IsWater)
                {
                    kind = DiffCellKind.MissingWater;
                    delta = (sbyte)t.Elevation;
                    missingWater++;
                }
                else if (!t.IsWater && l.IsWater)
                {
                    kind = DiffCellKind.ExtraWater;
                    delta = (sbyte)(-l.Elevation);
                    extraWater++;
                }
                else
                {
                    int te = t.EffectiveLandElevation;
                    int le = l.EffectiveLandElevation;
                    if (te == le)
                    {
                        kind = te == 0 ? DiffCellKind.AlignedEmpty : DiffCellKind.AlignedFeature;
                        if (isTargetFeature) completedTargetFeatures++;
                    }
                    else if (te > le)
                    {
                        kind = DiffCellKind.TooLow;
                        delta = (sbyte)Math.Clamp(te - le, 1, 9);
                        tooLow++;
                    }
                    else
                    {
                        kind = DiffCellKind.TooHigh;
                        delta = (sbyte)Math.Clamp(te - le, -9, -1);
                        tooHigh++;
                    }
                }

                cells[y, x] = new DiffCell(kind, delta, l, t, 0);
            }
        }

        var zones = PartitionZones(target, cells);

        return new BlueprintDiffResult(
            Width: w,
            Height: h,
            Cells: cells,
            Zones: zones,
            TotalTargetFeatureCells: totalTargetFeatures,
            CompletedTargetFeatureCells: completedTargetFeatures,
            TooLowCount: tooLow,
            TooHighCount: tooHigh,
            MissingWaterCount: missingWater,
            ExtraWaterCount: extraWater,
            WaterMismatchCount: waterMismatch,
            PlazaRect: target.PlazaRect,
            HasLiveData: hasLive);
    }

    public static SavePulseDelta ComputeSaveDelta(
        BlueprintDiffResult? previous,
        BlueprintDiffResult current,
        DateTime syncedAt)
    {
        int newlyCompleted = 0;
        int regressed = 0;

        if (previous is not null && previous.Width == current.Width && previous.Height == current.Height)
        {
            for (int y = 0; y < current.Height; y++)
            {
                for (int x = 0; x < current.Width; x++)
                {
                    bool prevBad = previous.Cells[y, x].IsMismatch;
                    bool currBad = current.Cells[y, x].IsMismatch;
                    if (prevBad && !currBad) newlyCompleted++;
                    else if (!prevBad && currBad) regressed++;
                }
            }
        }

        string timeStr = syncedAt.ToString("HH:mm:ss");
        int remaining = current.TotalMismatchCount;
        string summary;
        if (previous is null)
        {
            summary = remaining == 0
                ? $"已同步 {timeStr} | 蓝图已全部对齐"
                : $"已同步 {timeStr} | 待施工 {remaining} 格 ({current.CompletionPercent:F1}%)";
        }
        else if (newlyCompleted == 0 && regressed == 0)
        {
            summary = $"已同步 {timeStr} | 地形无变化, 剩余 {remaining} 处异常";
        }
        else if (regressed == 0)
        {
            summary = $"已同步 {timeStr} | 本次 +{newlyCompleted} 完成, {remaining} 处异常";
        }
        else
        {
            summary = $"已同步 {timeStr} | 本次 +{newlyCompleted} 完成 / -{regressed} 偏移, {remaining} 处异常";
        }

        return new SavePulseDelta(
            SyncedAt: syncedAt,
            NewlyCompleted: newlyCompleted,
            Regressed: regressed,
            TotalDone: current.CompletedTargetFeatureCells,
            TotalTarget: current.TotalTargetFeatureCells,
            RemainingIssues: remaining,
            SummaryText: summary);
    }

    /// <summary>
    /// Auto-partitions target blueprint non-ground features (Water, L2..L5 plateaus/cliffs)
    /// into 4-connected zone checklists with progress bars and compass labels relative to Plaza.
    /// </summary>
    private static IReadOnlyList<BlueprintZoneItem> PartitionZones(BlueprintGrid target, DiffCell[,] cells)
    {
        int w = target.Width;
        int h = target.Height;
        var visited = new bool[h, w];
        var rawZones = new List<(int Bucket, BlueprintLayerFilter Filter, string Tag, int MinX, int MinY, int MaxX, int MaxY, int Total, int Done, List<(int X, int Y)> Coords)>();

        static int GetBucket(BlueprintCell c)
        {
            if (c.IsWater) return 100;
            if (c.IsMountain) return Math.Clamp((int)c.Elevation, 1, 4);
            return 0;
        }

        var queue = new Queue<(int X, int Y)>();
        ReadOnlySpan<(int Dx, int Dy)> dirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (visited[y, x]) continue;
                var diff = cells[y, x];
                if (diff.Kind == DiffCellKind.OutOfBounds) continue;
                int bucket = GetBucket(diff.Target);
                if (bucket == 0) continue;

                visited[y, x] = true;
                queue.Enqueue((x, y));

                int minX = x, maxX = x, minY = y, maxY = y;
                int total = 0, done = 0;
                var coords = new List<(int X, int Y)>();

                while (queue.Count > 0)
                {
                    var (cx, cy) = queue.Dequeue();
                    coords.Add((cx, cy));
                    total++;
                    if (!cells[cy, cx].IsMismatch) done++;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    foreach (var (dx, dy) in dirs)
                    {
                        int nx = cx + dx, ny = cy + dy;
                        if ((uint)nx >= (uint)w || (uint)ny >= (uint)h || visited[ny, nx]) continue;
                        if (cells[ny, nx].Kind == DiffCellKind.OutOfBounds) continue;
                        if (GetBucket(cells[ny, nx].Target) != bucket) continue;
                        visited[ny, nx] = true;
                        queue.Enqueue((nx, ny));
                    }
                }

                var (filter, tag) = bucket switch
                {
                    100 => (BlueprintLayerFilter.Water, "水体"),
                    1 => (BlueprintLayerFilter.Layer1, "1层"),
                    2 => (BlueprintLayerFilter.Layer2, "2层"),
                    3 => (BlueprintLayerFilter.Layer3, "3层"),
                    _ => (BlueprintLayerFilter.Layer4, "4层"),
                };

                rawZones.Add((bucket, filter, tag, minX, minY, maxX, maxY, total, done, coords));
            }
        }

        // Filter out 1-2 cell noise if there are many components
        var filtered = rawZones.Count > 12
            ? rawZones.Where(z => z.Total >= 3).ToList()
            : rawZones;

        // Sort: incomplete zones first (by remaining cells descending), then larger zones first
        filtered.Sort((a, b) =>
        {
            int aDiff = a.Total - a.Done;
            int bDiff = b.Total - b.Done;
            bool aHasWork = aDiff > 0;
            bool bHasWork = bDiff > 0;
            if (aHasWork != bHasWork) return bHasWork.CompareTo(aHasWork);
            if (aDiff != bDiff) return bDiff.CompareTo(aDiff);
            return b.Total.CompareTo(a.Total);
        });

        double refX = target.PlazaRect is { } p ? p.X + p.Width * 0.5 : w * 0.5;
        double refY = target.PlazaRect is { } p2 ? p2.Y + p2.Height * 0.5 : h * 0.5;

        var result = new List<BlueprintZoneItem>(filtered.Count);
        for (int i = 0; i < filtered.Count; i++)
        {
            var z = filtered[i];
            int zoneId = i + 1;
            foreach (var (cx, cy) in z.Coords)
            {
                cells[cy, cx] = cells[cy, cx] with { ZoneId = zoneId };
            }

            double cxMean = (z.MinX + z.MaxX + 1) * 0.5;
            double cyMean = (z.MinY + z.MaxY + 1) * 0.5;
            string compass = FormatCompassRegion(cxMean - refX, cyMean - refY);
            string kindNoun = z.Bucket == 100
                ? (z.Total >= 25 ? "湖泊" : "水域")
                : (z.Total >= 40 ? "高台" : "崖块");
            string name = $"{compass}{z.Tag}{kindNoun} #{zoneId}";

            result.Add(new BlueprintZoneItem(
                Id: zoneId,
                Name: name,
                LayerTag: z.Tag,
                LayerFilter: z.Filter,
                MinX: z.MinX,
                MinY: z.MinY,
                MaxX: z.MaxX,
                MaxY: z.MaxY,
                TotalCells: z.Total,
                DoneCells: z.Done,
                DiffCells: z.Total - z.Done));
        }

        return result;
    }

    public static bool MatchesLayerFilter(DiffCell cell, BlueprintLayerFilter filter)
    {
        if (filter == BlueprintLayerFilter.DeltaOverview)
            return true;

        return filter switch
        {
            BlueprintLayerFilter.Water => cell.Target.IsWater || cell.Live.IsWater,
            BlueprintLayerFilter.Layer1 => (!cell.Target.IsWater && cell.Target.EffectiveLandElevation == 1)
                || (!cell.Live.IsWater && cell.Live.EffectiveLandElevation == 1),
            BlueprintLayerFilter.Layer2 => (!cell.Target.IsWater && cell.Target.EffectiveLandElevation == 2)
                || (!cell.Live.IsWater && cell.Live.EffectiveLandElevation == 2),
            BlueprintLayerFilter.Layer3 => (!cell.Target.IsWater && cell.Target.EffectiveLandElevation == 3)
                || (!cell.Live.IsWater && cell.Live.EffectiveLandElevation == 3),
            BlueprintLayerFilter.Layer4 => (!cell.Target.IsWater && cell.Target.EffectiveLandElevation >= 4)
                || (!cell.Live.IsWater && cell.Live.EffectiveLandElevation >= 4),
            _ => true,
        };
    }

    private static string FormatCompassRegion(double dx, double dy)
    {
        const double deadZone = 14.0;
        string ns = dy < -deadZone ? "北" : dy > deadZone ? "南" : "";
        string ew = dx < -deadZone ? "西" : dx > deadZone ? "东" : "";
        if (ns.Length == 0 && ew.Length == 0) return "中央";
        return ew + ns;
    }
}
