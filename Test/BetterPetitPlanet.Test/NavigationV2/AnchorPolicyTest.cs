using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.Test.NavigationV2;

public class AnchorPolicyTest
{
    [Theory]
    [InlineData(Suppression.BodyTurn)]
    [InlineData(Suppression.CameraTransaction)]
    [InlineData(Suppression.Restore)]
    [InlineData(Suppression.Tool)]
    [InlineData(Suppression.SingleStep)]
    [InlineData(Suppression.DoubleStep)]
    [InlineData(Suppression.NarrowLanding)]
    public void SuppressesEvenRecoveryAndMergesAtFirstSafeStop(Suppression phase)
    {
        var policy = new AnchorPolicy(true, anchored: true);
        Assert.Null(policy.Evaluate(25, true, phase));
        Assert.Null(policy.Evaluate(1, true, phase, Fixture.End));
        Assert.Null(policy.Evaluate(0, true, phase, confirmedFault: true));
        Assert.Null(policy.Evaluate(0, false));
        Assert.Equal(0, policy.MapOpens);
        var permit = policy.Evaluate(0, true)!;
        Assert.Equal(FixReason.Recovery, permit.Reason);
        Assert.Equal(0, policy.MapOpens);
        policy.MapOpened(permit);
        Assert.Throws<InvalidOperationException>(() => policy.MapOpened(permit));
        policy.Complete(permit, true);
        Assert.Null(policy.Evaluate(0, true, keyTarget: Fixture.End));
        Assert.Equal(1, policy.MapOpens);
    }

    [Fact]
    public void StartReadinessDistanceFailureAndKeyPriority()
    {
        var policy = new AnchorPolicy(true);
        Assert.Null(policy.Evaluate(0, true, northAndPitchReady: false));
        Assert.Null(policy.Evaluate(0, true, Suppression.BodyTurn));
        var start = policy.Evaluate(0, true)!;
        Assert.Equal(FixReason.Start, start.Reason);
        policy.MapOpened(start);
        policy.Complete(start, true);
        Assert.Null(policy.Evaluate(24.9, true));
        var distance = policy.Evaluate(.1, true)!;
        Assert.Equal(FixReason.LongDistance, distance.Reason);
        policy.Complete(distance, false);
        Assert.Equal(25, policy.DistanceM);
        var end = policy.Evaluate(0, true, keyTarget: Fixture.End)!;
        Assert.Equal(FixReason.KeyTarget, end.Reason);
        policy.MapOpened(end);
        policy.Complete(end, true);
        Assert.Equal(0, policy.DistanceM);
    }

    [Fact]
    public void LandmarkOnlyNeverPermitsMap()
    {
        var policy = new AnchorPolicy(false);
        var permit = policy.Evaluate(0, true)!;
        Assert.False(permit.UsesMap);
        Assert.Throws<InvalidOperationException>(() => policy.MapOpened(permit));
        policy.Complete(permit, true);
        Assert.Equal(0, policy.MapOpens);
    }
}
