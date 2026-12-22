using System.Text.Json;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

/// <summary>
/// Append-only JSONL telemetry recorder for coastal/inland fish shadow sightings and catches.
/// Uses AppPathResolver so paths are never hardcoded to a developer machine.
/// </summary>
public sealed class FishingHotspotRecorder(AppPathResolver paths)
{
    private readonly object _gate = new();
    private readonly string _filePath = paths.DataPath("navigation/fishing_hotspots.jsonl");

    public void RecordShadow(
        string mapKey, double col, double row, int layer,
        double waterYawDeg, double cameraYawDeg,
        int rawCount, int castableCount,
        double bestNormX, double bestNormY, double bestDist, float bestConf, string source)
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

    public void RecordCatch(
        string mapKey, double col, double row, int layer,
        double waterYawDeg, double cameraYawDeg,
        int catches, double elapsedMs, string source)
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

    private void Append(object payload)
    {
        try
        {
            string line = JsonSerializer.Serialize(payload);
            lock (_gate)
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.AppendAllText(_filePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Never disrupt live fishing on telemetry IO errors.
        }
    }
}
