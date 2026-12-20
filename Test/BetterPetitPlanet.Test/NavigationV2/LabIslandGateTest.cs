using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Navigation.V2;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.Test.NavigationV2;

public class LabIslandGateTest
{
    [Theory]
    [InlineData("auto")]
    [InlineData("island")]
    [InlineData("default")]
    [InlineData("2_27")]
    public void UnconfirmedIslandCannotBePrepared(string id)
    {
        var vm = new NavRunViewModel(new UnusedCoordinator(), cache: IslandCacheSessionTest.Session())
        { MapId = id, SelectedCase = NavCase.CoastV2 };
        Assert.False(vm.RunCommand.CanExecute(null));
        Assert.Null(vm.Request);
        Assert.Contains("缓存", vm.GateReason);
    }

    [Fact]
    public async Task NavigationObservesConsent()
    {
        var cache = IslandCacheSessionTest.Session();
        var nav = new NavRunViewModel(new UnusedCoordinator(), cache: cache) { SelectedCase = NavCase.HarvestTrees };
        Assert.False(nav.RunCommand.CanExecute(null));
        await cache.ReadAsync(true);
        Assert.True(nav.RunCommand.CanExecute(null));
        Assert.Same(cache.State.Map, nav.Request!.PreparedSource);
    }

    [Fact]
    public async Task OverriddenRequestCannotKeepAStaleRevision()
    {
        var cache = IslandCacheSessionTest.Session();
        await cache.ReadAsync(true);
        var vm = new NavRunViewModel(new UnusedCoordinator(), cache: cache) { SelectedCase = NavCase.CoastV1 };
        vm.Request = vm.Request;
        Assert.True(vm.RunCommand.CanExecute(null));
        await cache.ReadAsync();
        Assert.False(vm.RunCommand.CanExecute(null));
    }

    [Fact]
    public async Task CompositeSourceCannotDiscoverAnotherIsland()
    {
        var cache = IslandCacheSessionTest.Session();
        var source = new CompositeNavMapSource(cache: cache);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.LoadAsync("island").AsTask());
        await cache.ReadAsync(true);
        Assert.Same(cache.State.Map!.Grid, await source.LoadAsync("island"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.LoadAsync("2_27").AsTask());
    }

    [Fact]
    public void StaticRehearsalRemainsIndependent()
    {
        var vm = new NavRunViewModel(new UnusedCoordinator(), cache: IslandCacheSessionTest.Session())
        { SelectedCase = NavCase.CoastV2, MapId = "static-demo" };
        Assert.True(vm.RunCommand.CanExecute(null));
        Assert.Null(vm.Request!.PreparedSource);
    }

    [Fact]
    public void PreviewOnlyOffersFlowersAndCollectibles()
    {
        var service = new StubVisionLabService();
        var vm = new VisionLabPageViewModel(service);
        var flower = Assert.Single(vm.YoloModules);
        Assert.Equal("yolo_flower", flower.Id);
        Assert.Equal("collectible", Assert.Single(vm.BaseModules).Id);
        flower.IsEnabled = true;
        Assert.True(service.GetModules().Single(item => item.Id == flower.Id).IsEnabled);
    }

    private sealed class UnusedCoordinator : INavRunCoordinator
    {
        public Task<NavRunResult> RunAsync(NavRunRequest request, CancellationToken ct) => throw new NotSupportedException();
        public void RequestStop(Guid runId) => throw new NotSupportedException();
        public Task Completion => Task.CompletedTask;
    }
}
