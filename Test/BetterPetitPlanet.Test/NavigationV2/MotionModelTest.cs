using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.Test.NavigationV2;

public class MotionModelTest
{
    private static readonly MotionModel Model = new(new(), .6);
    private static readonly TwinState Origin = Fixture.Frame(new(0, 0, 0)).State;

    [Theory]
    [InlineData(90, KeyMask.D, 2.00031, 5.7772)]
    [InlineData(180, KeyMask.S, 2.00072, 5.7871)]
    [InlineData(0, KeyMask.W, 1.00068, 2.7844)]
    [InlineData(0, KeyMask.D, 2.00042, 5.1435)]
    [InlineData(0, KeyMask.S, 2.00034, 5.4769)]
    [InlineData(45, KeyMask.W | KeyMask.D, 2.00052, 5.7737)]
    [InlineData(180, KeyMask.Shift | KeyMask.S, 2.00059, 8.6797)]
    [InlineData(0, KeyMask.Ctrl | KeyMask.W, 2, 1.75)]
    public void ReplaysMeasuredHoldDurations(double facing, KeyMask keys, double seconds, double meters)
    {
        var result = Model.Hold(Origin with { BodyYawDeg = facing }, keys, seconds);
        Assert.InRange(Math.Abs(NavMath.Distance(result.Col, result.Row) * Model.Scale - meters), 0, .025);
        Assert.True(result.EstimatedDriftCells > 0);
        Assert.Equal(0, result.SpeedMps);
    }

    [Fact]
    public void PulseAndDirectLossAreMutuallyExclusiveAndTicksDoNotRestart()
    {
        var pulse = Model.Pulse(Origin, 90, 70);
        var pre = Model.Hold(pulse, KeyMask.D, 2);
        Assert.Equal((2 - .0697) * 2.9924, pre.Col * .6, 9);
        var a = Model.Integrate(Origin, KeyMask.D, 0, 0, .15);
        var b = Model.Integrate(a, KeyMask.D, 0, .15, 2);
        Assert.Equal((2 - .2816) * 2.9924, b.Col * .6, 9);
        Assert.Equal(.2119 * 2.9924, (pre.Col - b.Col) * .6, 9);
        Assert.Throws<InvalidOperationException>(() => Model.Pulse(Origin, 90, 170));
        Assert.Throws<InvalidOperationException>(() => MotionProfile.LossSeconds(KeyMask.W, 45, 0));
        Assert.Throws<ArgumentException>(() => Model.Hold(Origin, KeyMask.W | KeyMask.S, 2));
    }

    [Fact]
    public void NormalizedKeysRotateWithCameraAndMenusNeverDisplace()
    {
        var axis = Model.Hold(Origin, KeyMask.W, 2);
        var diag = Model.Hold(Origin with { BodyYawDeg = 45 }, KeyMask.W | KeyMask.D, 2);
        Assert.Equal(-axis.Row, NavMath.Distance(diag.Row, diag.Col), 10);
        Assert.Equal(-diag.Row, diag.Col, 10);
        var rotated = MotionModel.Rotate(Origin, 90);
        Assert.Equal(0, rotated.BodyYawDeg);
        var east = Model.Hold(rotated, KeyMask.W, 2);
        Assert.True(east.Col > 0);
        Assert.Equal(0, east.Row, 10);
        foreach (var mode in new[] { InputMode.Map, InputMode.Phone, InputMode.Tool, InputMode.Aim })
            Assert.Equal(Origin, Model.Hold(Origin, KeyMask.W, 2, mode));
    }

    private static MotionEvent Event(long seq, long time, MotionEventKind kind, KeyMask keys = KeyMask.None) =>
        new(seq, time, kind, keys, 0, 0, 0, true);

    [Fact]
    public void JumpDriftBeyondGridUsesValidatedEdgeLandingOnlyWithinTolerance()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(4, 2), Fixture.Rectangle(4, 2), []);
        var twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(new(2, 1, 0), 90));
        twin.Apply(Event(1, 0, MotionEventKind.Down, KeyMask.D));
        twin.Apply(Event(2, 0, MotionEventKind.JumpSeen) with { ForwardM = 1.2 });
        twin.Apply(Event(3, 900, MotionEventKind.Up, KeyMask.D));
        Assert.Equal(4, twin.Current.State.Col, 6);
        var landing = Event(4, 1000, MotionEventKind.Landed);
        Assert.Throws<InvalidOperationException>(() => twin.Apply(landing with { Landing = new CellId(0, 1, 0) }));
        var result = twin.Apply(landing with { Landing = new CellId(3, 1, 0) });
        Assert.Equal(MotionPhase.Landing, result.Phase);
        Assert.Equal(3, result.State.Col);
    }

    [Fact]
    public async Task DelayedFixIntegratesOnlyRemainingTimeAndWatcherPublishesCorrectedPose()
    {
        var g = GridEdgeBuilder.Build(Fixture.Metadata(20, 2), Fixture.Rectangle(20, 2), []);
        var frame = Fixture.Frame(new(1, 1, 0), 90);
        var twin = new NavigationDigitalTwin(g, new(), frame, 3);
        await using var watch = twin.WatchAsync().GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(frame, watch.Current);
        Assert.Throws<InvalidOperationException>(() => twin.Apply(Event(2, 10, MotionEventKind.Tick)));
        twin.Apply(Event(1, 10, MotionEventKind.Down, KeyMask.D));
        twin.Apply(Event(2, 300, MotionEventKind.Tick));
        twin.Apply(Event(3, 1010, MotionEventKind.Up, KeyMask.D));
        var fix = new PositionFix(g.Metadata.Key, new(4, 1), 0, 0, null, .15, .9, 510, "sample");
        var result = twin.Correct(fix);
        Assert.Equal(4 + .5 * 2.9924 / .6, result.State.Col, 9);
        Assert.True(result.State.EstimatedDriftCells > .15);
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(result, watch.Current);
        Assert.Throws<InvalidOperationException>(() => twin.Correct(fix with { CapturedMs = 500 }));
        Assert.Throws<InvalidOperationException>(() => twin.Correct(fix with { Map = default }));
        Assert.Throws<InvalidOperationException>(() => twin.Apply(Event(4, 1011, MotionEventKind.Tick) with { OverlayVersion = 1 }));
    }

    [Fact]
    public void InvalidPositionIsNeverOriginAndMapMovementIsIgnored()
    {
        var g = GridEdgeBuilder.Build(Fixture.Metadata(2, 2), Fixture.Rectangle(2, 2), []);
        var twin = new NavigationDigitalTwin(g, new(), Fixture.Frame(default) with { PositionValid = false });
        Assert.True(double.IsNaN(twin.Current.State.Col));
        Assert.Throws<InvalidOperationException>(() => twin.Apply(Event(1, 0, MotionEventKind.Down, KeyMask.W)));
        twin.Correct(new(g.Metadata.Key, new(1, 1), 0, 0, 0, .1, .9, 0, "start"));
        twin.Apply(Event(1, 1, MotionEventKind.Down, KeyMask.W) with { Mode = InputMode.Map });
        twin.Apply(Event(2, 2001, MotionEventKind.Up, KeyMask.W) with { Mode = InputMode.Map });
        Assert.Equal(1, twin.Current.State.Row);
        Assert.Equal(.1, twin.Current.State.EstimatedDriftCells);
    }

    [Fact]
    public void DirectionIsNotIntegratedAgainDuringJump()
    {
        var (grid, _) = Fixture.Terrace();
        var twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(new(2, 2, 0), 90));
        twin.Apply(Event(1, 0, MotionEventKind.Down, KeyMask.D));
        twin.Apply(Event(2, 0, MotionEventKind.JumpSeen) with { ForwardM = 1.2 });
        twin.Apply(Event(3, 200, MotionEventKind.Tick));
        Assert.Equal(2, twin.Current.State.Col);
        twin.Apply(Event(4, 950, MotionEventKind.Landed) with { Landing = new(4, 2, 1) });
        Assert.Equal(4, twin.Current.State.Col, 10);
        Assert.Equal(1, twin.Current.State.Layer);
    }

    [Fact]
    public void LandingAcceptsSupportedCellWithinIntervalAndRejectsFarTarget()
    {
        var (grid, _) = Fixture.Terrace();
        var frame = Fixture.Frame(new(4, 2, 1), 90);
        frame = frame with { State = frame.State with { Col = 4.49 } };
        var twin = new NavigationDigitalTwin(grid, new(), frame);
        twin.Apply(Event(1, 0, MotionEventKind.Down, KeyMask.D) with { WaitingForStepPrompt = true });
        twin.Apply(Event(2, 500, MotionEventKind.JumpSeen) with { ForwardM = 1.5 });
        Assert.Throws<InvalidOperationException>(() =>
            twin.Apply(Event(3, 1450, MotionEventKind.Landed) with { Landing = new(1, 2, 0) }));
        twin.Apply(Event(3, 1450, MotionEventKind.Landed) with { Landing = new(6, 2, 2) });
        Assert.Equal(6.99, twin.Current.State.Col, 6);
        Assert.Equal(2, twin.Current.State.Layer);
    }
}
