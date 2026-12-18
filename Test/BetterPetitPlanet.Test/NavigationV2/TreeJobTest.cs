using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Patrol.Trees;

namespace BetterPetitPlanet.Test.NavigationV2;

public class TreeJobTest
{
    private static TreeCandidate Tree(int x) => new($"tree-{x}", new(x, 24), 0, [new(x, 24, 0)], .6, "fixture");

    private static CoastSession Session(Action<NavGoal>? beforeArrival = null) =>
        new(GridEdgeBuilder.Build(Fixture.Metadata(39, 31), Fixture.Rectangle(39, 31), []))
        { BeforeArrival = beforeArrival };

    [Fact]
    public void LocalTreeRouteDoesNotLoopToEarnAPredictedMapFix()
    {
        var goal = new CellId(6, 5, 0);
        var cells = Fixture.Rectangle(12, 12).Select(c => c.Id == goal ? c with { ClearanceM = .3 } : c);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(12, 12), cells, []);
        var start = Fixture.Frame(new(5, 5, 0), 90);
        start = start with { State = start.State with { EstimatedDriftCells = 1.4 } };
        var planner = new RoutePreRehearsalPlanner(new() { AnchorMeters = 2 });
        var route = planner.Rehearse(grid, Fixture.Empty(grid),
            new(start, [new(goal, .7, false, null)], TreeJob.Policy, "CN-0.2"));
        Assert.Equal(goal, Assert.Single(route.Segments.SelectMany(s => s.Edges)).To);
    }

    [Fact]
    public async Task NoPickupPromptAfterSwingsDoesNotCountAsCleared()
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.Hit, SwingResult.Hit, SwingResult.Hit) { Pickup = PickupResult.NoPrompt };
        Assert.Equal(TreeOutcome.Uncertain, await actions.HarvestAsync(nav));
        Assert.Equal(1 + actions.RingSize, actions.Collections);
    }

    [Fact]
    public async Task ThreeHitsCollectAtStandAndOneCleanRing()
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.Hit, SwingResult.Hit, SwingResult.Hit);

        Assert.Equal(TreeOutcome.Cleared, await actions.HarvestAsync(nav));
        Assert.Equal(new[] { 1, 2, 3 }, actions.Attempts);
        Assert.True(actions.RingSize > 0);
        Assert.Equal(1 + actions.RingSize, actions.Collections);
        Assert.Equal(actions.Collections, nav.Arrived.Count);
    }

    [Fact]
    public async Task FirstReflectionStopsWithoutPickup()
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.Reflected);

        Assert.Equal(TreeOutcome.Reflected, await actions.HarvestAsync(nav));
        Assert.Single(actions.Attempts);
        Assert.Equal(0, actions.Collections);
    }

    [Fact]
    public async Task EmptyStaminaRetriesTheSameSwingAfterRecovery()
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.Hit, SwingResult.StaminaEmpty, SwingResult.Hit, SwingResult.Hit);

        Assert.Equal(TreeOutcome.Cleared, await actions.HarvestAsync(nav));
        Assert.Equal(new[] { 1, 2, 2, 3 }, actions.Attempts);
        Assert.Equal(1, actions.Recoveries);
        Assert.Equal(3, actions.Hits);
    }

    [Theory]
    [InlineData(SwingResult.StaminaEmpty, 1)]
    [InlineData(SwingResult.OutOfFood, 0)]
    public async Task OutOfFoodCollectsExistingDropsAndStopsBeforeNextTree(SwingResult result, int recoveries)
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.Hit, result) { CanRecover = false };
        var planner = new TreeStandPlanner();
        var overlay = new SessionObstacleOverlay(nav.Grid);
        var job = new TreeJob(actions, planner, overlay, actions, actions);
        var runner = new TreeHarvestRunner(actions, actions, planner, job, nav, overlay);

        var summary = await runner.HarvestAllAsync(2, default);

        Assert.Equal(new TreeHarvestSummary(2, 1, 0, 0, 0, 0, 0, 0, true, "OutOfFood"), summary);
        Assert.Equal(1, actions.Verifications);
        Assert.Equal(recoveries, actions.Recoveries);
        Assert.Equal(1 + actions.RingSize, actions.Collections);
        Assert.Equal(actions.Collections, nav.Singles.Count);
    }

    [Fact]
    public async Task ImmatureTreeIsRejectedBeforeSwinging()
    {
        await using var nav = Session();
        var actions = new Actions { Mature = false };

        Assert.Equal(TreeOutcome.Rejected, await actions.HarvestAsync(nav));
        Assert.Equal(1, actions.Verifications);
        Assert.Empty(actions.Attempts);
        Assert.Equal(0, actions.Collections);
    }

    [Fact]
    public async Task PersistentPartialPickupStopsAfterTwoRings()
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.Hit, SwingResult.Hit, SwingResult.Hit) { Pickup = PickupResult.Partial };

        Assert.Equal(TreeOutcome.Partial, await actions.HarvestAsync(nav));
        Assert.Equal(1 + 2 * actions.RingSize, actions.Collections);
    }

    [Fact]
    public async Task MissAndUnknownConsumeAttemptsWithoutExtraSwings()
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.Miss, SwingResult.Unknown, SwingResult.Miss);

        Assert.Equal(TreeOutcome.Uncertain, await actions.HarvestAsync(nav));
        Assert.Equal(new[] { 1, 2, 3 }, actions.Attempts);
        Assert.Equal(0, actions.Collections);
    }

    [Fact]
    public async Task ThirdConsecutiveEmptyStaminaStopsRetries()
    {
        await using var nav = Session();
        var actions = new Actions(SwingResult.StaminaEmpty, SwingResult.StaminaEmpty, SwingResult.StaminaEmpty);

        Assert.Equal(TreeOutcome.OutOfFood, await actions.HarvestAsync(nav));
        Assert.Equal(new[] { 1, 1, 1 }, actions.Attempts);
        Assert.Equal(0, actions.Collections);
    }

    [Fact]
    public async Task FailedRingNavigationRemainsPartialAfterCleanRetry()
    {
        int visits = 0;
        await using var nav = Session(_ =>
        {
            if (++visits == 2) throw new InvalidOperationException("RouteExecutionFailed: blocked");
        });
        var actions = new Actions(SwingResult.Hit, SwingResult.Reflected);

        Assert.Equal(TreeOutcome.Partial, await actions.HarvestAsync(nav));
        Assert.Equal(1 + 2 * actions.RingSize, visits);
        Assert.Equal(visits - 1, actions.Collections);
    }

    private sealed class Actions(params SwingResult[] swings) : IObjectAnchorSource, ITreeDiscovery,
        ITreeAxeActions, ITreePickupActions
    {
        public bool Mature { get; init; } = true;
        public bool CanRecover { get; init; } = true;
        public PickupResult Pickup { get; init; } = PickupResult.Clean;
        public List<int> Attempts { get; } = [];
        public int Hits { get; private set; }
        public int Verifications { get; private set; }
        public int Recoveries { get; private set; }
        public int Collections { get; private set; }
        public int RingSize { get; private set; }

        public Task<TreeOutcome> HarvestAsync(INavigationSession nav) =>
            new TreeJob(this, new(), new SessionObstacleOverlay(nav.Grid), this, this)
                .HarvestAsync(Tree(19), nav, default);

        public ImmutableArray<TreeCandidate> FindCandidates(MapKey map, CancellationToken ct) => [Tree(19), Tree(26)];

        public ImmutableArray<TreeCandidate> FilterCanopies(INavGridProvider grid,
            ImmutableArray<TreeCandidate> candidates, CancellationToken ct) => candidates;

        public Task<bool> VerifyMatureAsync(TreeCandidate tree, Arrival stand, CancellationToken ct)
        {
            Verifications++;
            return Task.FromResult(Mature);
        }

        public Task<SwingResult> SwingAsync(Arrival stand, TreeStand treeStand, int swingNumber, CancellationToken ct)
        {
            var result = swings[Attempts.Count];
            Attempts.Add(swingNumber);
            if (result == SwingResult.Hit) Hits++;
            return Task.FromResult(result);
        }

        public Task<bool> RecoverStaminaAsync(CancellationToken ct)
        {
            Recoveries++;
            return Task.FromResult(CanRecover);
        }

        public Task<PickupResult> CollectAtAsync(Arrival stand, TreeStand treeStand, CancellationToken ct)
        {
            RingSize = treeStand.PickupRing.Length;
            Collections++;
            return Task.FromResult(Pickup);
        }
    }
}
