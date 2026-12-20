using System;
using System.IO;
using System.Text.Json;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing;

/// <summary>
/// Append-only JSONL telemetry recorder for coastal/inland fish shadow sightings and catches,
/// enabling future hotspot heatmap aggregation without affecting runtime patrol latency.
/// </summary>
internal static class FishingHotspotRecorder
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(
        AppPathResolver.InstallRoot, "data", "navigation", "fishing_hotspots.jsonl");

    public static void RecordShadow(
        string mapKey,
        double col,
        double row,
        int layer,
        double waterYawDeg,
        double cameraYawDeg,
        int rawCount,
        int castableCount,
        double bestNormX,
        double bestNormY,
        double bestDist,
        float bestConf,
        string source)
    {
        Append(new
        {
            utc = DateTime.UtcNow.ToString("O"),
            map = mapKey,
            col = Math.Round(col, 2),
            row = Math.Round(row, 2),
            layer,
            waterYaw = Math.Round(waterYawDeg, 1),
            camYaw = Math.Round(cameraYawDeg, 1),
            kind = "shadow",
            raw = rawCount,
            castable = castableCount,
            nx = Math.Round(bestNormX, 3),
            ny = Math.Round(bestNormY, 3),
            dist = Math.Round(bestDist, 3),
            conf = Math.Round(bestConf, 3),
            source
        });
    }

    public static void RecordCatch(
        string mapKey,
        double col,
        double row,
        int layer,
        double waterYawDeg,
        double cameraYawDeg,
        int catches,
        double elapsedMs,
        string source)
    {
        Append(new
        {
            utc = DateTime.UtcNow.ToString("O"),
            map = mapKey,
            col = Math.Round(col, 2),
            row = Math.Round(row, 2),
            layer,
            waterYaw = Math.Round(waterYawDeg, 1),
            camYaw = Math.Round(cameraYawDeg, 1),
            kind = "caught",
            catches,
            elapsedMs = Math.Round(elapsedMs, 1),
            source
        });
    }

    private static void Append(object payload)
    {
        try
        {
            string line = JsonSerializer.Serialize(payload);
            lock (Gate)
            {
                string? dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Never disrupt live fishing on telemetry IO errors.
        }
    }
}
