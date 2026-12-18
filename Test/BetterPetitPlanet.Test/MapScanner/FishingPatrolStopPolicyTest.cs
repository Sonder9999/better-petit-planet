using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class FishingPatrolStopPolicyTest
{
    [Fact]
    public void StopPolicyBoundsLateTargetConfirmation()
    {
        FishingPatrolStopDecision Check(int elapsed, int rounds = 0, int limit = 180) =>
            FishingPatrolStopPolicy.Evaluate(FishingAssistStage.Idle, rounds, elapsed, 10, limit, confirmingTarget: true);
        Assert.Equal(FishingPatrolStopDecision.Continue, Check(10));
        Assert.Equal(FishingPatrolStopDecision.NextStop, Check(16));
        Assert.Equal(FishingPatrolStopDecision.NextStop, Check(10, rounds: 1));
        Assert.Equal(FishingPatrolStopDecision.Abort, Check(15, limit: 15));
    }

    [Fact]
    public void StopPolicyRunsTheExistingEngineThroughShadowScanAndCast()
    {
        var engine = new FishingReelAssistEngine(new() { AutoCastEnabled = true, AutoAimYawEnabled = false });
        var idle = new FishingFrameObservation(0, 1920, 1080,
            new(FishingToolType.FishingRod, 1, TabVisible: true), new(), new(), new());
        Assert.DoesNotContain(engine.Step(idle), c => c is FishingMouseButtonCommand { Pressed: true });
        Assert.Equal(FishingPatrolStopDecision.NextStop,
            FishingPatrolStopPolicy.Evaluate(engine.Stage, engine.CompletedRounds, 10, 10, 180));
        var fish = idle with { Shadow = new(ShadowType.SingleShadow, new(960, 550)) };
        engine.Step(fish with { TimestampMs = 100 });
        var cast = engine.Step(fish with { TimestampMs = 200 });
        Assert.Contains(cast, c => c is FishingMouseButtonCommand { Pressed: true });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.Equal(FishingPatrolStopDecision.Continue,
            FishingPatrolStopPolicy.Evaluate(engine.Stage, 0, 10, 10, 180));
        Assert.Contains(engine.Reset(), c => c is FishingMouseButtonCommand { Pressed: false });
    }

    [Fact]
    public async Task PriorityGateRunsOnlyOneBodyAndPropagatesCancellation()
    {
        using var stop = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AutomationPriorityGate(null, "test")
            .RunAsync(async ct => { calls++; stop.Cancel(); await Task.Delay(10, ct); }, stop.Token));
        Assert.Equal(1, calls);
    }
    [Theory]
    [InlineData(FishingAssistStage.Idle, 0, 9, FishingPatrolStopDecision.Continue)]
    [InlineData(FishingAssistStage.Idle, 0, 10, FishingPatrolStopDecision.NextStop)]
    [InlineData(FishingAssistStage.Idle, 1, 1, FishingPatrolStopDecision.NextStop)]
    [InlineData(FishingAssistStage.Aiming, 0, 10, FishingPatrolStopDecision.Continue)]
    [InlineData(FishingAssistStage.WaitingBite, 0, 10, FishingPatrolStopDecision.Continue)]
    [InlineData(FishingAssistStage.Reeling, 0, 10, FishingPatrolStopDecision.Continue)]
    [InlineData(FishingAssistStage.Settling, 1, 10, FishingPatrolStopDecision.Continue)]
    [InlineData(FishingAssistStage.Retracting, 0, 10, FishingPatrolStopDecision.Continue)]
    [InlineData(FishingAssistStage.Reeling, 0, 180, FishingPatrolStopDecision.Abort)]
    public void StopPolicyNeverMovesDuringAnUnfinishedCast(FishingAssistStage stage, int rounds, double seconds,
        object expected) =>
        Assert.Equal((FishingPatrolStopDecision)expected, FishingPatrolStopPolicy.Evaluate(stage, rounds, seconds, 10, 180));

    [Fact]
    public void StopPolicyWaitsForTabHudAfterCatchBeforeMovingToNextStop()
    {
        Assert.Equal(FishingPatrolStopDecision.Continue,
            FishingPatrolStopPolicy.Evaluate(FishingAssistStage.Idle, completedRounds: 1, elapsedSeconds: 6, 10, 180, tabVisible: false));
        Assert.Equal(FishingPatrolStopDecision.Continue,
            FishingPatrolStopPolicy.Evaluate(FishingAssistStage.Idle, completedRounds: 0, elapsedSeconds: 16, 10, 180, tabVisible: false));
        Assert.Equal(FishingPatrolStopDecision.NextStop,
            FishingPatrolStopPolicy.Evaluate(FishingAssistStage.Idle, completedRounds: 1, elapsedSeconds: 6, 10, 180, tabVisible: true));
        Assert.Equal(FishingPatrolStopDecision.NextStop,
            FishingPatrolStopPolicy.Evaluate(FishingAssistStage.Idle, completedRounds: 0, elapsedSeconds: 16, 10, 180, tabVisible: true));
        Assert.Equal(FishingPatrolStopDecision.Abort,
            FishingPatrolStopPolicy.Evaluate(FishingAssistStage.Idle, completedRounds: 1, elapsedSeconds: 180, 10, 180, tabVisible: false));
    }
}
