using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Telemetry;

internal sealed class FishingRunLog(string? dataDirectory, TimeProvider? clock = null)
{
    private static readonly object FileGate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly List<string> _lines = [];

    public void Node(string mode, int loop, FishingNode node)
    {
        var cell = node.Stop.Goal.Cell;
        string spot = node.SpotId ?? FormattableString.Invariant($"{cell.Col},{cell.Row},{cell.Layer}@{node.Stop.WaterYawDeg}");
        Write("FishTourNode", new()
        {
            ["mode"] = mode, ["loop"] = loop, ["nodeId"] = node.Id, ["spotId"] = spot,
            ["kind"] = node.Kind, ["result"] = node.Result, ["arrivalError"] = node.Arrival?.ErrorCells,
            ["drift"] = node.Arrival?.Pose.State.EstimatedDriftCells, ["caught"] = node.Totals.Caught
        }, node.Totals, node.Totals.Seconds.Sum());
    }

    public void Loop(string mode, int loop, int nodes, FishingTotals totals, double elapsed)
    {
        Write("FishTourLoop", new()
        {
            ["mode"] = mode, ["loop"] = loop, ["nodes"] = nodes, ["visited"] = totals.Visited,
            ["skipped"] = totals.Skipped, ["caught"] = totals.Caught, ["noFish"] = totals.NoFish,
            ["rejected"] = totals.Rejected
        }, totals, elapsed);

        try
        {
            string data = dataDirectory ?? new AppPathResolver().DataDirectory;
            string directory = Path.Combine(data, "navigation");
            lock (FileGate)
            {
                Directory.CreateDirectory(directory);
                File.AppendAllLines(Path.Combine(directory, "fishing_runs.jsonl"), _lines);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Trace.TraceWarning("FishingRunLogWriteFailed Mode={0} Loop={1} Error={2}", mode, loop, ex.Message);
        }
        finally { _lines.Clear(); }
    }

    private void Write(string tag, Dictionary<string, object?> values, FishingTotals totals, double elapsed)
    {
        try
        {
            foreach (var activity in Enum.GetValues<FishingActivity>())
                values["sec" + activity] = Math.Round(totals.Seconds[(int)activity], 3);
            values["turns"] = totals.Turns;
            values["mapOpens"] = totals.MapOpens;
            values["restoreView"] = totals.RestoreView;
            values["ratePerHour"] = Math.Round(totals.Rate(elapsed), 1);
            values["elapsedSeconds"] = Math.Round(elapsed, 3);
            values["event"] = tag;
            values["utc"] = _clock.GetUtcNow().UtcDateTime;
            string line = JsonSerializer.Serialize(values);
            Trace.TraceInformation("[{0}] {1}", tag, line);
            _lines.Add(line);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("FishingRunLogFormatFailed Tag={0} Error={1}", tag, ex.Message);
        }
    }
}
