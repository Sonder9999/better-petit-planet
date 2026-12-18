using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.Test.NavigationV2;

public class GroundTurnPulseTest
{
    [Theory]
    [InlineData(180, 45, KeyMask.W | KeyMask.D, SegmentKind.Diagonal45)] // 4B
    [InlineData(315, 0, KeyMask.W, SegmentKind.Axis)] // 4C
    [InlineData(270, 0, KeyMask.W, SegmentKind.Axis)]
    [InlineData(225, 45, KeyMask.W | KeyMask.D, SegmentKind.Diagonal45)]
    public async Task PreTurnAlignsTwinBeforeWalking(double from, double target, KeyMask keys, SegmentKind kind)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(6, 6), Fixture.Rectangle(6, 6), []);
        var start = Fixture.Frame(new(1, 4, 0), from);
        var goal = new CellId(kind == SegmentKind.Diagonal45 ? 4 : 1, 1, 0);
        var profile = new MotionProfile();
        var plan = new RoutePreRehearsalPlanner(profile).Rehearse(grid, Fixture.Empty(grid),
            new(start, [new(goal, .01, true, null)], Fixture.Policy(true), profile.Id));
        var segment = Assert.Single(plan.Segments);
        Assert.Equal(kind, segment.Kind);
        Assert.Equal(keys, segment.Keys);
        Assert.Equal(70, segment.PreTurnMs);

        var twin = new NavigationDigitalTwin(grid, profile, start);
        var input = new RecordingInput(twin);
        long now = 0;
        var ground = new GroundMotion(input, twin, clockMs: () => now, delayAsync: (delay, _) =>
        {
            now += (long)delay.TotalMilliseconds;
            return Task.CompletedTask;
        });
        var result = await ground.ExecuteSegmentAsync(segment, CancellationToken.None);

        Assert.True(result.Completed);
        Assert.True(result.PreTurnExecuted);
        Assert.Equal(new[] { keys, keys }, input.Presses.Select(p => p.Keys));
        var aligned = input.Presses[1].Before;
        Assert.Equal(70, aligned.MonoMs);
        Assert.Equal(MotionPhase.Idle, aligned.Phase);
        Assert.Equal(start.State with { BodyYawDeg = target, EstimatedDriftCells = profile.Walking.PulseCells },
            aligned.State);

        var model = new MotionModel(profile, grid.Metadata.Spec.MetersPerCell);
        Assert.Equal(Math.Ceiling(segment.HoldMs), result.HeldMs);
        Assert.Equal(model.Hold(aligned.State, keys, result.HeldMs / 1000), result.FinalFrame.State);
        Assert.Equal(model.Hold(aligned.State, keys, segment.HoldMs / 1000).EstimatedDriftCells,
            segment.DriftAfterCells, 10);
        Assert.Equal(target, segment.ExpectedEnd.BodyYawDeg);
    }

    private sealed class RecordingInput(INavigationDigitalTwin twin) : INavInput, IAsyncDisposable
    {
        public List<(KeyMask Keys, TwinFrame Before)> Presses { get; } = [];
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport => throw new NotSupportedException();
        public ScreenMetricProfile Profile => throw new NotSupportedException();

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct)
        {
            Presses.Add((keys, twin.Current));
            return ValueTask.FromResult<IAsyncDisposable>(this);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task ReleaseAsync() => Task.CompletedTask;
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) => throw new NotSupportedException();
        public Task ClickAsync(Uv target, CancellationToken ct) => throw new NotSupportedException();
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => throw new NotSupportedException();
    }
}
