using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using Newtonsoft.Json;
using Serilog;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;

internal sealed class FishingRunLog(string? dataDirectory, ILogger logger)
{
    private static readonly object FileGate = new();
    private readonly List<string> _lines = [];
    private const string TimingFields = " secWalk={secWalk:F3} secStep={secStep:F3} secTurn={secTurn:F3}" +
        " secSettle={secSettle:F3} secScan={secScan:F3} secFish={secFish:F3} secMapFix={secMapFix:F3}" +
        " secRecovery={secRecovery:F3} turns={turns} mapOpens={mapOpens} restoreView={restoreView}" +
        " ratePerHour={ratePerHour:F1} elapsedSeconds={elapsedSeconds:F3}";

    public void Node(string mode, int loop, FishingNode node)
    {
        var cell = node.Stop.Goal.Cell;
        string spot = node.SpotId ?? FormattableString.Invariant($"{cell.Col},{cell.Row},{cell.Layer}@{node.Stop.WaterYawDeg}");
        Write("FishTourNode", " nodeId={nodeId} spotId={spotId:l} kind={kind:l} result={result:l}" +
            " arrivalError={arrivalError} drift={drift} caught={caught}", new()
        {
            ["mode"] = mode, ["loop"] = loop, ["nodeId"] = node.Id, ["spotId"] = spot,
            ["kind"] = node.Kind, ["result"] = node.Result, ["arrivalError"] = node.Arrival?.ErrorCells,
            ["drift"] = node.Arrival?.Pose.State.EstimatedDriftCells, ["caught"] = node.Totals.Caught
        }, node.Totals, node.Totals.Seconds.Sum());
    }

    public void Loop(string mode, int loop, int nodes, FishingTotals totals, double elapsed)
    {
        Write("FishTourLoop", " nodes={nodes} visited={visited} skipped={skipped} caught={caught}" +
            " noFish={noFish} rejected={rejected}", new()
        {
            ["mode"] = mode, ["loop"] = loop, ["nodes"] = nodes, ["visited"] = totals.Visited,
            ["skipped"] = totals.Skipped, ["caught"] = totals.Caught, ["noFish"] = totals.NoFish,
            ["rejected"] = totals.Rejected
        }, totals, elapsed);

        try
        {
            string data = dataDirectory ?? Path.Combine(AppPathResolver.InstallRoot, "data");
            string directory = Path.Combine(data, "navigation");
            lock (FileGate)
            {
                Directory.CreateDirectory(directory);
                File.AppendAllLines(Path.Combine(directory, "fishing_runs.jsonl"), _lines);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Warning(ex, "Could not append fishing telemetry for {Mode} loop {Loop}", mode, loop);
        }
        finally { _lines.Clear(); }
    }

    private void Write(string tag, string fields, Dictionary<string, object?> values, FishingTotals totals, double elapsed)
    {
        try
        {
            foreach (var activity in Enum.GetValues<FishingActivity>())
                values["sec" + activity] = totals.Seconds[(int)activity];
            values["turns"] = totals.Turns;
            values["mapOpens"] = totals.MapOpens;
            values["restoreView"] = totals.RestoreView;
            values["ratePerHour"] = totals.Rate(elapsed);
            values["elapsedSeconds"] = elapsed;
            logger.Information("[" + tag + "] mode={mode:l} loop={loop}" + fields + TimingFields, values.Values.ToArray());
            values["event"] = tag;
            values["utc"] = DateTime.UtcNow;
            _lines.Add(JsonConvert.SerializeObject(values, Formatting.None));
        }
        catch (Exception ex) { Log.Warning(ex, "Could not record {FishingEvent}", tag); }
    }
}
