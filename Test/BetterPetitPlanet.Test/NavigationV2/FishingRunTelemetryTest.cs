using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class FishingRunTelemetryTest : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory();
    public void Dispose() => _data.Delete(recursive: true);
    private JObject[] ReadRun() => File.ReadLines(Path.Combine(_data.FullName, "navigation", "fishing_runs.jsonl"))
        .Select(JObject.Parse).ToArray();

    private static PatrolStop Stop(int col, double yaw = 0) =>
        new(new(new(col, 10, 0), 1.15, false, null), yaw, 1, [], ViewYawDeg: yaw);

    [Fact]
    public void OnlyOlderSpotTourDefaultPairUpgradesOnce()
    {
        var json = """{"PatrolPlanner":"SpotTour","CoastSimplifyCells":1.2,"CoastScanStrideCells":4.0}""";
        var settings = JsonConvert.DeserializeObject<FishingConfig>(json)!;
        Assert.Equal((2d, 10d), (settings.CoastSimplifyCells, settings.CoastScanStrideCells));
        settings.CoastSimplifyCells = 1.2;
        settings.CoastScanStrideCells = 4;
        var saved = JObject.FromObject(settings).ToObject<FishingConfig>()!;
        Assert.Equal((1.2, 4d), (saved.CoastSimplifyCells, saved.CoastScanStrideCells));
        var custom = JsonConvert.DeserializeObject<FishingConfig>(json.Replace("4.0", "7.0"))!;
        Assert.Equal((1.2, 7d), (custom.CoastSimplifyCells, custom.CoastScanStrideCells));
    }

    [Fact]
    public void OlderProfilesKeepLegacyAndAllowPartialOverrides()
    {
        var old = JsonConvert.DeserializeObject<AppConfig>("""{"AutoFishing":{"PatrolMode":"Inland"}}""")!;
        Assert.Equal("Inland", old.AutoFishing.PatrolMode);
        Assert.Equal(PatrolPlanner.Legacy, old.Fishing.PatrolPlanner);
        var legacy = JObject.FromObject(old.Fishing);
        Assert.Null(legacy[nameof(FishingConfig.CoastSimplifyCells)]);
        Assert.Null(legacy[nameof(FishingConfig.CoastScanStrideCells)]);
        Assert.Null(legacy[nameof(FishingConfig.CoastRouting)]);
        old.Fishing.CoastScanStrideCells = 4;
        old.Fishing.CoastSimplifyCells = 1.2;
        var saved = JObject.FromObject(old.Fishing).ToObject<FishingConfig>()!;
        Assert.Equal(4, saved.CoastScanStrideCells);
        Assert.Equal(1.2, saved.CoastSimplifyCells);
        Assert.Equal(0.45, old.Fishing.MaxCastDropM);
        Assert.False(old.Fishing.SideCastAllowed);
        Assert.Equal(1500, old.Fishing.SelectorTimeLimitMs);
        Assert.Equal(45, old.Nav.AnchorDistanceInlandM);
        Assert.Equal(80, old.Nav.AnchorDistanceCoastM);
        Assert.Equal(500, old.Nav.CameraSettleMaxMs);
        var roundTrip = JObject.FromObject(old);
        Assert.Equal("Legacy", (string?)roundTrip["Fishing"]!["PatrolPlanner"]);
        var custom = JsonConvert.DeserializeObject<AppConfig>("""{"Fishing":{"PatrolPlanner":"SpotTour"},"Nav":null}""")!;
        Assert.Equal(PatrolPlanner.SpotTour, custom.Fishing.PatrolPlanner);
        var tour = JObject.FromObject(custom.Fishing);
        Assert.Equal(10, (double)tour[nameof(FishingConfig.CoastScanStrideCells)]!);
        Assert.Equal(2, (double)tour[nameof(FishingConfig.CoastSimplifyCells)]!);
        Assert.Equal(3.6, custom.Fishing.CastReachM);
        Assert.Equal(500, custom.Nav.CameraSettleMaxMs);
    }

    [Fact]
    public async Task NestedTimersPartitionWallTimeAndIncludeTrailingCameraSettle()
    {
        double clock = 10;
        var telemetry = new FishingRunTelemetry(() => clock, _data.FullName);
        var stop = Stop(8);
        var arrival = new Arrival(stop.Goal, Fixture.Frame(stop.Goal.Cell), null, .25, true);
        var live = new LiveFishingStopRunner(fishRound: _ =>
        {
            clock += 6;
            return Task.FromResult(StopResult.NoFish);
        }) { Telemetry = telemetry };
        telemetry.Prepare("Inland", [stop]);
        using (telemetry.BeginLoop(1))
        {
            telemetry.BeginNode(0, stop);
            using (telemetry.Measure(FishingActivity.Walk))
            {
                clock += 1;
                using (telemetry.Measure(FishingActivity.Step)) clock += 2;
                using (telemetry.Measure(FishingActivity.Scan)) clock += 5;
                using (telemetry.Measure(FishingActivity.Recovery))
                {
                    clock += 8;
                    telemetry.RestoreView();
                    using (telemetry.Measure(FishingActivity.MapFix)) { telemetry.MapOpened(); clock += 7; }
                }
            }
            telemetry.Record(arrival, await live.FishAsync(arrival, stop, default), live.LastCaughtCount);
            using (telemetry.Measure(FishingActivity.Turn))
            {
                clock += 3;
                using (telemetry.Measure(FishingActivity.Settle)) clock += 4;
            }
        }
        var rows = ReadRun();
        Assert.Equal(2, rows.Length);
        Assert.Equal(.25, rows[0].Value<double>("arrivalError"));
        Assert.Equal("NoFish", rows[0].Value<string>("result"));
        foreach (var row in rows)
        {
            var times = Enum.GetValues<FishingActivity>().Select(a => row.Value<double>("sec" + a)).ToArray();
            Assert.Equal(new double[] { 1, 2, 3, 4, 5, 6, 7, 8 }, times);
            Assert.True(Math.Abs(times.Sum() - (clock - 10)) / (clock - 10) < .05);
            Assert.Equal(1, row.Value<int>("turns"));
            Assert.Equal(1, row.Value<int>("mapOpens"));
            Assert.Equal(1, row.Value<int>("restoreView"));
        }
    }

    [Theory]
    [InlineData("Inland")]
    [InlineData("Coast")]
    public async Task LegacyPatrolAppendsIndependentLoopAndNodeRecords(string mode)
    {
        var sink = new LogSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        double seconds = 0;
        var telemetry = new FishingRunTelemetry(() => seconds, _data.FullName, logger);
        await using var session = new CoastSession(await CoastFixture.LoadAsync());
        var runner = new FishingPatrolRunner(new Lake(), new CoastPatrolPlanner(), session,
            new SessionObstacleOverlay(session.Grid), new CatchFish(() => seconds += 2), telemetry);
        var result = mode == "Inland"
            ? await runner.RunInlandAsync(CastSector.DefaultPreliminary, 2, default)
            : await runner.RunCoastAsync(CoastMode.Fine, true, 2, default);
        Assert.Equal(2, result.CompletedLoops);
        var rows = ReadRun();
        var loops = rows.Where(r => r.Value<string>("event") == "FishTourLoop").ToArray();
        Assert.Equal(2, loops.Length);
        Assert.Equal(result.VisitedStops, rows.Length - 2);
        for (int i = 0; i < loops.Length; i++)
        {
            var row = loops[i];
            Assert.Equal(mode, row.Value<string>("mode"));
            Assert.Equal(i + 1, row.Value<int>("loop"));
            Assert.Equal(result.CaughtCount / 2, row.Value<int>("caught"));
            Assert.Equal(3600, row.Value<double>("ratePerHour"));
            Assert.Equal(row.Value<double>("elapsedSeconds"), row.Value<double>("secFish"));
            Assert.Contains(sink.Messages, s => s.StartsWith($"[FishTourLoop] mode={mode} loop={i + 1} nodes=") &&
                s.Contains(" secMapFix=") && s.Contains(" ratePerHour="));
        }
    }

    [Fact]
    public void OpportunitySuspendsLegAndCancellationFlushesOnlyStartedNodes()
    {
        double seconds = 0;
        var telemetry = new FishingRunTelemetry(() => seconds, _data.FullName);
        var first = Stop(8);
        var second = Stop(12);
        var extra = Stop(10);
        telemetry.Prepare("Coast", [first, second, Stop(14)]);
        using var cts = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
        {
            using var lap = telemetry.BeginLoop(1);
            telemetry.BeginNode(0, first);
            seconds += 1;
            using (telemetry.BeginOpportunity(extra))
            using (telemetry.Measure(FishingActivity.Fish))
            {
                seconds += 4;
                telemetry.Record(new(extra.Goal, Fixture.Frame(extra.Goal.Cell), null, .1, true), StopResult.Caught, 2);
            }
            telemetry.BeginNode(0, first);
            seconds += 2;
            telemetry.Skip(unreachable: true);
            telemetry.BeginNode(1, second);
            seconds += 3;
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
        });
        var rows = ReadRun();
        Assert.Equal(4, rows.Length);
        Assert.Equal("MoveScan", rows[0].Value<string>("kind"));
        Assert.Equal(4, rows[0].Value<double>("secFish"));
        Assert.Equal("Unreachable", rows[1].Value<string>("result"));
        Assert.Equal(3, rows[1].Value<double>("elapsedSeconds"));
        Assert.Equal("Interrupted", rows[2].Value<string>("result"));
        Assert.Equal(1, rows[3].Value<int>("skipped"));
        Assert.Equal(2, rows[3].Value<int>("caught"));
        Assert.Equal(10, rows[3].Value<double>("elapsedSeconds"));
        Assert.DoesNotContain(TourNodeState.Current, telemetry.Progress.States);
    }

    [Fact]
    public async Task CoordinatorPublishesTourBeforeFirstLegAndRendersStatesAndHeading()
    {
        var grid = await CoastFixture.LoadAsync();
        var map = grid.Metadata with { Entrance = new("pier", new(19, 29), 0, 0, 0, 0) };
        var coordinator = new NavRunCoordinator(new StaticGridNavMapSource(new(1, map, [.. grid.Cells], [])),
            options: new() { UseCrossProcessMutex = false, DiagnosticsRoot = _data.FullName });
        var snapshots = new List<MinimapSnapshot>();
        coordinator.MinimapUpdated += snapshots.Add;
        var run = await coordinator.RunAsync(new(Guid.NewGuid(), NavCase.FishCoast, RunMode.Rehearse,
            "test", "CN-0.2", [], 1, TimeSpan.FromMinutes(1), null, null));
        Assert.Equal("Completed", run.Outcome);
        var preview = snapshots.First();
        Assert.Empty(preview.PlannedPath);
        Assert.True(preview.TourNodes.Length > 2);
        Assert.Equal(preview.TourNodes.Length + 1, preview.TourPath.Length);
        Assert.Equal(preview.TourNodes.Length, snapshots.Last().TourNodes.Length);
        Assert.True(snapshots.Last().Telemetry!.EstimatedSeconds > 0);
        var renderer = new MinimapRenderer();
        using var original = renderer.Render(preview);
        using var noLine = renderer.Render(preview with { TourPath = [] });
        using var active = renderer.Render(preview with { NodeStates = preview.NodeStates.SetItem(1, TourNodeState.Current) });
        using var rotated = renderer.Render(preview with { TourNodes = preview.TourNodes.SetItem(1,
            preview.TourNodes[1] with { ViewYawDeg = preview.TourNodes[1].ViewYawDeg + 90 }) });
        foreach (var image in new[] { noLine, active, rotated })
            Assert.True(Cv2.Norm(original, image, NormTypes.L1) > 0);
    }

    private sealed class Lake : ILakeCoveragePlanner
    {
        public CoveragePlan Solve(INavGridProvider grid, ObstacleView obstacles, CellId start, CastSector sector,
            CancellationToken ct) => new([Stop(8), Stop(10, 90)], [], false, 1, 1, 2, [1]);
    }

    private sealed class CatchFish(Action advance) : IFishingStopRunner
    {
        public int LastCaughtCount => 2;
        public Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct)
        {
            advance();
            return Task.FromResult(StopResult.Caught);
        }
    }

    private sealed class LogSink : ILogEventSink
    {
        public List<string> Messages { get; } = [];
        public void Emit(LogEvent logEvent) => Messages.Add(logEvent.RenderMessage());
    }
}
