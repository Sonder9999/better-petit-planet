using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.Navigation;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class UniversalPatrolAndBeachcombingTest
{
    [Fact]
    public void BankScaleLearnsOvershootAndRejectsWrapOrWrongDirection()
    {
        Assert.Equal(13.39, CameraServo.EstimateBankScale(27.9, -37.1, -77.3, 27.9)!.Value, 2);
        Assert.Equal(11.54, CameraServo.EstimateBankScale(27.9, 30.2, 73, 27.9)!.Value, 2);
        Assert.Null(CameraServo.EstimateBankScale(11.58, 33, 68.6, 27.9));
        Assert.Null(CameraServo.EstimateBankScale(27.9, 85, 173, 27.9));
        Assert.Null(CameraServo.EstimateBankScale(27.9, 45, -45, 27.9));
        Assert.Null(CameraServo.EstimateBankScale(27.9, 0, 0, 27.9));
        Assert.True(CameraServo.IsReversedBankHeading(296.5, -14.4, 108.9));
        Assert.False(CameraServo.IsReversedBankHeading(350, 20, 14));
        Assert.Equal(277.3, UniversalPatrolSession.ConfirmedReverseYaw(102.3, 92.3, 330)!.Value, 1);
        Assert.Equal(180.0, UniversalPatrolSession.ConfirmedReverseYaw(358, 2, 130)!.Value);
        Assert.Null(UniversalPatrolSession.ConfirmedReverseYaw(110, 92, 330));
        Assert.Null(UniversalPatrolSession.ConfirmedReverseYaw(330, 331, 330));
        Assert.Equal(278.0, UniversalPatrolSession.ConfirmedReverseYaw(97.3, 98.7, 203.3)!.Value, 1);
    }

    [Fact]
    public async Task CooperationGateBlocksCatchDuringNavNonWalkAndDelaysNonWalkUntilCatchFinishes()
    {
        var gate = new PatrolActionCooperationGate();

        // While NavNonWalk (e.g., M-map open) is active, CatchAction must be rejected.
        await gate.EnterNavNonWalkAsync(CancellationToken.None);
        Assert.True(gate.IsNavNonWalkActive);
        Assert.False(gate.TryEnterCatchAction());
        gate.ExitNavNonWalk();
        Assert.False(gate.IsNavNonWalkActive);

        // Entering CatchAction immediately yields walking and blocks NavNonWalk until exit + hold window.
        Assert.True(gate.TryEnterCatchAction());
        Assert.True(gate.ShouldYieldWalk);

        var enterNonWalk = gate.EnterNavNonWalkAsync(CancellationToken.None);
        await Task.Delay(40);
        Assert.False(enterNonWalk.IsCompleted);

        gate.ExitCatchAction(holdAfterMs: 60);
        Assert.True(gate.ShouldYieldWalk);
        await enterNonWalk.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(gate.IsNavNonWalkActive);
        gate.ExitNavNonWalk();
    }

    [Fact]
    public async Task BeachcombingPatrolCoordinatorRunsCoastalLoopWithoutStopFacingAndRestoresWorldOnCancel()
    {
        using var cts = new CancellationTokenSource();
        var session = new FakeUniversalSession();
        var gate = new PatrolActionCooperationGate();
        int laps = 0;
        session.OnCoastCompleted = () =>
        {
            laps++;
            if (laps >= 2) cts.Cancel();
        };

        var coordinator = new BeachcombingPatrolCoordinator(session, gate, NullLogger.Instance, stopDwellMs: 250);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.RunAsync(cts.Token, repeat: true));

        Assert.Equal(2, session.CoastCalls);
        Assert.NotNull(session.LastCoastOptions);
        Assert.False(session.LastCoastOptions!.RequireStopFacing);
        Assert.False(session.LastCoastOptions.VerifyDryBankOnArrival);
        Assert.Equal(250, session.LastCoastOptions.StopDwellMs);
        Assert.NotNull(session.LastCoastOptions.ShouldYieldMove);
        Assert.NotNull(session.LastCoastOptions.OnMoveYielded);
        Assert.NotNull(session.LastCoastOptions.BeforeNonWalkActionAsync);
        Assert.NotNull(session.LastCoastOptions.AfterNonWalkAction);
        Assert.Equal(1, session.RestoreCalls);
        Assert.Equal("BeachcombingPatrol", session.LastRestoreTag);
        Assert.True(session.ReleaseCalls >= 2);
        Assert.False(gate.IsNavNonWalkActive);
        Assert.False(gate.ShouldYieldWalk);
    }

    [Fact]
    public async Task BeachcombingPatrolCoordinatorRestoresWorldEvenWhenCoastalLoopFaults()
    {
        var session = new FakeUniversalSession { FailCoast = true };
        var gate = new PatrolActionCooperationGate();
        var coordinator = new BeachcombingPatrolCoordinator(session, gate, NullLogger.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.RunAsync(CancellationToken.None, repeat: false));

        Assert.Equal(1, session.RestoreCalls);
        Assert.True(session.ReleaseCalls >= 2);
        Assert.False(gate.IsNavNonWalkActive);
    }

    [Theory]
    [InlineData(null, BeachcombingPatrolMode.ManualQuickCatch, BeachcombingPatrolRoutes.ManualRouteLabel)]
    [InlineData("手动跑图 + 高亮标瞬发", BeachcombingPatrolMode.ManualQuickCatch, BeachcombingPatrolRoutes.ManualRouteLabel)]
    [InlineData("手动跑图 + 高亮标瞬发 (一期)", BeachcombingPatrolMode.ManualQuickCatch, BeachcombingPatrolRoutes.ManualRouteLabel)]
    [InlineData("全海滩循环巡逻", BeachcombingPatrolMode.CoastalLoop, BeachcombingPatrolRoutes.CoastalLoopRouteLabel)]
    [InlineData("全海滩循环巡逻 (后续规划)", BeachcombingPatrolMode.CoastalLoop, BeachcombingPatrolRoutes.CoastalLoopRouteLabel)]
    [InlineData("CoastalLoop", BeachcombingPatrolMode.CoastalLoop, BeachcombingPatrolRoutes.CoastalLoopRouteLabel)]
    public void BeachcombingRouteParserNormalizesCurrentAndLegacyLabels(
        string? raw,
        BeachcombingPatrolMode expectedMode,
        string expectedLabel)
    {
        Assert.Equal(expectedMode, BeachcombingPatrolRoutes.ParseMode(raw));
        Assert.Equal(expectedLabel, BeachcombingPatrolRoutes.NormalizeLabel(raw));
    }

    [Fact]
    public void BeachcombingDefaultsRemainManualAndCnCompatibleAndViewModelBindsBothRoutes()
    {
        var config = new BeachcombingConfig();
        Assert.Equal(BeachcombingPatrolRoutes.ManualRouteLabel, config.PatrolRoute);
        Assert.False(config.RequireBlueLocalNameplate);
        Assert.False(config.AutoSwitchClampEnabled);

        var stub = new StubBeachcombingService();
        var vm = new BeachcombingPageViewModel(stub);
        Assert.Equal(new[] { BeachcombingPatrolRoutes.ManualRouteLabel, BeachcombingPatrolRoutes.CoastalLoopRouteLabel }, vm.PatrolRoutes);
        Assert.True(vm.CanChangePatrol);

        vm.PatrolRoute = BeachcombingPatrolRoutes.CoastalLoopRouteLabel;
        Assert.Equal(BeachcombingPatrolRoutes.CoastalLoopRouteLabel, stub.PatrolRoute);
        Assert.True(vm.IsCoastalPatrolSelected);

        vm.RequireBlueLocalNameplate = true;
        Assert.True(stub.RequireBlueLocalNameplate);

        vm.AutoSwitchClampEnabled = true;
        Assert.True(stub.AutoSwitchClampEnabled);
    }

    private sealed class FakeUniversalSession : IUniversalPatrolSession
    {
        public List<double> Turns { get; } = [];
        public double CameraYawDeg { get; private set; } = 35;
        public double GetWaterFacingYaw(bool coastal) => coastal ? 185 : 270;
        public Task AlignStationaryYawAsync(double yaw, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Turns.Add(yaw);
            CameraYawDeg = yaw;
            return Task.CompletedTask;
        }
        public bool IsWalking { get; set; }
        public int InlandCalls { get; private set; }
        public int CoastCalls { get; private set; }
        public int VerifyDryCalls { get; private set; }
        public int CameraResyncCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public string? LastRestoreTag { get; private set; }
        public CoastalPatrolExecutionOptions? LastCoastOptions { get; private set; }
        public bool FailCoast { get; init; }
        public Action? OnCoastCompleted { get; set; }

        public void ReleaseInputs() => ReleaseCalls++;

        public void ThrowIfInterrupted(CancellationToken ct, string reason) => ct.ThrowIfCancellationRequested();

        public async Task<InlandPatrolResult> RunInlandLoopAsync(
            Func<CancellationToken, Task>? onArrival = null,
            CancellationToken ct = default)
        {
            InlandCalls++;
            if (onArrival is not null)
                await onArrival(ct);
            return new InlandPatrolResult(1, 1, "diag", 0);
        }

        public async Task<CoastalPatrolResult> RunCoastalLoopAsync(
            CoastalPatrolExecutionOptions? options = null,
            Func<CancellationToken, Task>? onArrival = null,
            CancellationToken ct = default)
        {
            CoastCalls++;
            LastCoastOptions = options;
            if (FailCoast)
            {
                return new CoastalPatrolResult(
                    Succeeded: false, Aborted: false, PlannedTotalStops: 28, RequestedVisitStops: 28,
                    VisitedStops: 0, SkippedStops: 0, TotalMapOpens: 0, TotalStalls: 0,
                    NewlyPatchedObstacles: 0, ReturnedToStart: false,
                    Message: "Missing aligned atlas.", RoutePreviewPath: null, DiagnosticDir: null, OwnedKeysCount: 0);
            }
            if (onArrival is not null)
                await onArrival(ct);
            OnCoastCompleted?.Invoke();
            return new CoastalPatrolResult(
                Succeeded: true, Aborted: false, PlannedTotalStops: 28, RequestedVisitStops: 28,
                VisitedStops: 28, SkippedStops: 0, TotalMapOpens: 12, TotalStalls: 0,
                NewlyPatchedObstacles: 0, ReturnedToStart: true,
                Message: "OK", RoutePreviewPath: null, DiagnosticDir: null, OwnedKeysCount: 0);
        }

        public Task<CoastalMoveToCellResult> NavigateToCellAsync(
            GridCell goalCell,
            LabMoveMode mode = LabMoveMode.Walk,
            double arrivalToleranceCells = CoastalPatrolExecutor.ArrivalToleranceCells,
            bool requireVerifiedArrival = false,
            CoastalPatrolExecutionOptions? options = null,
            CancellationToken ct = default) =>
            Task.FromResult(new CoastalMoveToCellResult(true, false, goalCell, 0, 0, 0, "OK", 0));

        public Task VerifySafeDryStandAsync(
            bool coastal,
            bool reprobeIfInland = true,
            double minOceanMeters = 1.15,
            CancellationToken ct = default)
        {
            VerifyDryCalls++;
            return Task.CompletedTask;
        }

        public Task ResyncAfterCameraAlterationAsync(string logTag, CancellationToken ct = default)
        {
            CameraResyncCalls++;
            return Task.CompletedTask;
        }

        public Task RestoreWorldAsync(string logTag = "UniversalPatrol")
        {
            RestoreCalls++;
            LastRestoreTag = logTag;
            return Task.CompletedTask;
        }

        public void Dispose() => ReleaseInputs();
    }
}
