using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Xunit;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class NavRunViewModelTest : IDisposable
{
    private readonly string _tempDir;

    public NavRunViewModelTest()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "bpp_nav_v2_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static StaticGridNavMapSource CreateStaticMapSource(string mapId = "static-demo")
    {
        var cells = ImmutableArray.CreateBuilder<NavCell>();
        for (int c = 0; c < 8; c++)
        for (int r = 0; r < 6; r++)
        {
            cells.Add(new NavCell(
                new CellId(c, r, 0),
                ElevationM: 0.0,
                Tags: Region.OpenArea,
                Surface: Surface.Clear,
                ClearanceM: 0.6,
                RiskSeconds: 0.0,
                WaterBodyId: null,
                BankLayer: null,
                WaterSurfaceM: null));
        }

        var meta = new MapMetadata(
            new MapKey(mapId, "v1"),
            new GridSpec(8, 6, 0.6, 0.6, 0),
            Atlas: null,
            Entrance: new Anchor("entrance", new GridPoint(1, 1), 0, 0, 0, 0.05),
            Landmarks: ImmutableArray<Anchor>.Empty,
            SupportsMapUi: false,
            SupportsRescue: true);

        var package = new StaticGridPackage(1, meta, cells.ToImmutable(), ImmutableArray<GridLink>.Empty);
        return new StaticGridNavMapSource(package);
    }

    private sealed class BlockingMapSource(INavMapSource inner, TaskCompletionSource entered, TaskCompletionSource release) : INavMapSource
    {
        public async ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return await inner.LoadAsync(mapId, ct).ConfigureAwait(false);
        }
    }

    private sealed class StubCoordinator(Func<NavRunRequest, CancellationToken, Task<NavRunResult>> handler) : INavRunCoordinator
    {
        public Task Completion { get; private set; } = Task.CompletedTask;
        public List<Guid> StopRequests { get; } = [];

        public Task<NavRunResult> RunAsync(NavRunRequest request, CancellationToken ct)
        {
            var t = handler(request, ct);
            Completion = t;
            return t;
        }

        public void RequestStop(Guid runId) => StopRequests.Add(runId);
    }

    [Fact]
    public async Task StaticGridRehearse_CompletesEndToEndWithDiagnosticsMinimapAndZeroOwnedKeys()
    {
        var source = CreateStaticMapSource("static-demo");
        var coordinator = new NavRunCoordinator(
            source,
            options: new NavRunCoordinatorOptions { DiagnosticsRoot = _tempDir, UseCrossProcessMutex = false });
        var renderer = new MinimapRenderer();
        var minimapService = new LiveMinimapNavigationService(coordinator, renderer);
        var vm = new NavRunViewModel(coordinator, dispatch: a => a());

        var req = new NavRunRequest(
            Guid.NewGuid(),
            NavCase.PointToPoint,
            RunMode.Rehearse,
            "static-demo",
            "CN-0.2",
            ImmutableArray.Create(new NavGoal(new CellId(6, 4, 0), 0.5, true, null)),
            MaxLoops: 1,
            Timeout: TimeSpan.FromSeconds(15),
            TurnDeg: null,
            StepCount: null);

        vm.Request = req;
        Assert.True(vm.RunCommand.CanExecute(null), vm.GateReason);
        await vm.RunCommand.ExecuteAsync(null);

        Assert.NotNull(vm.LastResult);
        Assert.Equal("Completed", vm.LastResult!.Outcome);
        Assert.Equal(0, vm.LastResult.OwnedKeys);
        Assert.Equal(0, vm.LastResult.OwnedButtons);
        Assert.Equal(0, vm.LastResult.InFlight);
        Assert.Equal(0, vm.LastResult.MapOpens);
        Assert.Equal(1, vm.LastResult.CompletedGoals);
        Assert.True(vm.LastResult.ArrivalErrorCells <= 0.5);
        Assert.Equal(0, vm.OwnedKeys);
        Assert.False(vm.IsRunning);
        Assert.True(vm.CanEditParameters);
        Assert.Contains("Completed", vm.ResultJson);

        // Verify all four diagnostic artifacts exist and summary parses cleanly.
        string dir = vm.LastResult.EvidenceDir;
        Assert.True(File.Exists(Path.Combine(dir, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(dir, "plan.json")));
        Assert.True(File.Exists(Path.Combine(dir, "events.jsonl")));
        Assert.True(File.Exists(Path.Combine(dir, "summary.json")));

        using var summaryDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "summary.json")));
        Assert.Equal("Completed", summaryDoc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(0, summaryDoc.RootElement.GetProperty("ownedKeys").GetInt32());

        // Verify LiveMinimapNavigationService received real snapshot and renders bitmap.
        Assert.NotNull(minimapService.LatestSnapshot);
        using var bmp = minimapService.RenderLatestBitmap(256);
        Assert.NotNull(bmp);
        Assert.False(bmp!.Empty());
        Assert.Equal(256, bmp.Width);
        Assert.Equal(256, bmp.Height);
    }

    [Fact]
    public async Task Coordinator_HandlesConcurrentBusyTimeoutCancelAndIgnoresStaleStop()
    {
        var baseSource = CreateStaticMapSource("static-demo");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingSource = new BlockingMapSource(baseSource, entered, release);

        var coordinator = new NavRunCoordinator(
            blockingSource,
            options: new NavRunCoordinatorOptions { DiagnosticsRoot = _tempDir, UseCrossProcessMutex = false });

        var run1Id = Guid.NewGuid();
        var req1 = new NavRunRequest(
            run1Id, NavCase.PointToPoint, RunMode.Rehearse, "static-demo", "CN-0.2",
            ImmutableArray.Create(new NavGoal(new CellId(5, 3, 0), 0.5, true, null)),
            1, TimeSpan.FromSeconds(10), null, null);

        var task1 = coordinator.RunAsync(req1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // 1. Concurrent run with different RunId returns Busy immediately.
        var reqBusy = req1 with { RunId = Guid.NewGuid() };
        var busyResult = await coordinator.RunAsync(reqBusy);
        Assert.Equal("Busy", busyResult.Outcome);
        Assert.Equal("Busy", busyResult.FailureCode);
        Assert.Equal(0, busyResult.OwnedKeys);

        // 2. Duplicate request with same RunId returns same active task.
        Assert.Same(task1, coordinator.RunAsync(req1));

        // 3. Stale RequestStop for an unrelated/old RunId does NOT cancel run1.
        coordinator.RequestStop(Guid.NewGuid());
        Assert.False(task1.IsCompleted);

        release.TrySetResult();
        var res1 = await task1;
        Assert.Equal("Completed", res1.Outcome);
        Assert.Equal(0, res1.OwnedKeys);

        // 4. Timeout cancellation cancels cleanly with OwnedKeys == 0.
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutCoord = new NavRunCoordinator(
            new BlockingMapSource(baseSource, entered2, neverRelease),
            options: new NavRunCoordinatorOptions { DiagnosticsRoot = _tempDir, UseCrossProcessMutex = false });

        var timeoutReq = req1 with { RunId = Guid.NewGuid(), Timeout = TimeSpan.FromMilliseconds(80) };
        var timeoutRes = await timeoutCoord.RunAsync(timeoutReq);
        Assert.Equal("Cancelled", timeoutRes.Outcome);
        Assert.Equal(0, timeoutRes.OwnedKeys);
        Assert.Equal(0, timeoutRes.OwnedButtons);
        Assert.Equal(0, timeoutRes.InFlight);

        // 5. Stale Stop from run1 does not affect a newly started run3.
        var run3Id = Guid.NewGuid();
        var req3 = req1 with { RunId = run3Id };
        var coord3 = new NavRunCoordinator(
            baseSource,
            options: new NavRunCoordinatorOptions { DiagnosticsRoot = _tempDir, UseCrossProcessMutex = false });
        coord3.RequestStop(run1Id);
        var res3 = await coord3.RunAsync(req3);
        Assert.Equal("Completed", res3.Outcome);
    }

    [Fact]
    public async Task NavCaseRunner_ParsesArgsValidatesLiveFlagAndMapsAllExitCodes()
    {
        var source = CreateStaticMapSource("static-demo");
        var coordinator = new NavRunCoordinator(
            source,
            options: new NavRunCoordinatorOptions { DiagnosticsRoot = _tempDir, UseCrossProcessMutex = false });
        var runner = new NavCaseRunner(coordinator);

        // 1. Valid Rehearse JSON -> Exit 0 + summary JSON written.
        string casePath = Path.Combine(_tempDir, "case_rehearse.json");
        string outPath = Path.Combine(_tempDir, "out_rehearse.json");
        File.WriteAllText(casePath, """
            {
              "case": "PointToPoint",
              "mode": "Rehearse",
              "mapId": "static-demo",
              "profileId": "CN-0.2",
              "goals": [{ "col": 6, "row": 4, "layer": 0, "toleranceCells": 0.5, "keyTarget": true }],
              "maxLoops": 1,
              "timeoutSeconds": 30
            }
            """);

        Assert.True(NavCaseRunner.TryParseArgs([$"--nav-case={casePath}", $"--nav-out={outPath}"], out var cli));
        Assert.NotNull(cli);
        var report = await runner.RunAsync(cli!);
        Assert.Equal(NavCaseRunner.ExitCompleted, report.ExitCode);
        Assert.True(File.Exists(outPath));
        Assert.Equal(0, report.Result!.OwnedKeys);

        // 2. Live case without --nav-live -> Exit 2.
        string livePath = Path.Combine(_tempDir, "case_live.json");
        File.WriteAllText(livePath, """
            { "case": "Locate", "mode": "Live", "mapId": "static-demo", "maxLoops": 1, "timeoutSeconds": 30 }
            """);
        Assert.True(NavCaseRunner.TryParseArgs([$"--nav-case={livePath}"], out var cliNoLive));
        var noLiveReport = await runner.RunAsync(cliNoLive!);
        Assert.Equal(NavCaseRunner.ExitInvalidArgs, noLiveReport.ExitCode);
        Assert.Equal("LiveModeRequiresNavLiveFlag", noLiveReport.ErrorMessage);

        // 3. Conflict with --review-pages -> Exit 2.
        Assert.True(NavCaseRunner.TryParseArgs([$"--nav-case={casePath}", "--review-pages=Home"], out var conflictCli));
        var conflictReport = await runner.RunAsync(conflictCli!);
        Assert.Equal(NavCaseRunner.ExitInvalidArgs, conflictReport.ExitCode);

        // 4. Exit code mapping for Busy(3), Cancelled(4), Failure(5), ReleaseFault(6).
        Assert.Equal(NavCaseRunner.ExitBusy, NavCaseRunner.MapExitCode(new NavRunResult(Guid.NewGuid(), "Busy", "Busy", "", 0, 0, 0, 0, null, 0)));
        Assert.Equal(NavCaseRunner.ExitCancelled, NavCaseRunner.MapExitCode(new NavRunResult(Guid.NewGuid(), "Cancelled", "Cancelled", "", 0, 0, 0, 0, null, 0)));
        Assert.Equal(NavCaseRunner.ExitFailure, NavCaseRunner.MapExitCode(new NavRunResult(Guid.NewGuid(), "Failed", "NoPath", "", 0, 0, 0, 0, null, 0)));
        Assert.Equal(NavCaseRunner.ExitReleaseFault, NavCaseRunner.MapExitCode(new NavRunResult(Guid.NewGuid(), "Completed", null, "", 0, OwnedKeys: 1, 0, 0, null, 1)));
        Assert.Equal(NavCaseRunner.ExitReleaseFault, NavCaseRunner.MapExitCode(new NavRunResult(Guid.NewGuid(), "ReleaseFault", "StuckKey", "", 0, 0, 0, 0, null, 0)));
    }

    [Fact]
    public async Task NavRunViewModel_ValidatesInputsLocksParametersWhileRunningAndAllowsIndependentStop()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<NavRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new StubCoordinator((req, _) =>
        {
            started.TrySetResult();
            return finish.Task;
        });

        var vm = new NavRunViewModel(stub, dispatch: a => a());

        // Invalid goals blocks execution.
        vm.GoalsText = "invalid-goal";
        Assert.False(vm.RunCommand.CanExecute(null));
        Assert.False(string.IsNullOrWhiteSpace(vm.GateReason));

        vm.GoalsText = "4,3,0";
        Assert.True(vm.RunCommand.CanExecute(null));
        Assert.True(vm.CanEditParameters);

        var runTask = vm.RunCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Parameters locked while running, Stop independently responsive.
        Assert.True(vm.IsRunning);
        Assert.False(vm.CanEditParameters);
        Assert.False(vm.RunCommand.CanExecute(null));
        Assert.True(vm.StopCommand.CanExecute(null));

        vm.StopCommand.Execute(null);
        Assert.Single(stub.StopRequests);

        finish.TrySetResult(new NavRunResult(stub.StopRequests[0], "Cancelled", "Cancelled", _tempDir, 0, 0, 0, 0, null, 0));
        await runTask;

        Assert.False(vm.IsRunning);
        Assert.True(vm.CanEditParameters);
        Assert.Equal("Cancelled", vm.LastResult!.Outcome);
        Assert.Equal(0, vm.LastResult.OwnedKeys);
    }
}
