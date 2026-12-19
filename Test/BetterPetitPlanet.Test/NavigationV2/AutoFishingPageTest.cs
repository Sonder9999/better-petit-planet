using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class AutoFishingPageTest
{
    [Fact]
    public async Task StationaryNeedsNoCacheAndReadingRequiresConfirmation()
    {
        var service = new StubAutoFishingService();
        var page = new AutoFishingPageViewModel(service, IslandCacheSessionTest.Session());
        Assert.Equal(new[] { "原地钓鱼", "海边巡岸", "内陆多池" }, page.PatrolModes);
        Assert.False(page.RequiresIsland);
        Assert.True(page.CanStart);
        Assert.Null(AutoFishingService.PatrolBlockReason(FishingPatrolMode.Stationary, false, false));

        page.SelectedPatrolModeIndex = 1;
        Assert.True(page.RequiresIsland);
        page.RequestCacheReadCommand.Execute(null);
        Assert.True(page.ShowReadNotice);
        Assert.False(page.CanStart);
        page.CancelCacheReadCommand.Execute(null);
        await page.ConfirmCacheReadCommand.ExecuteAsync(null);
        Assert.Equal("未读取", page.IslandCacheStatus);
        page.RequestCacheReadCommand.Execute(null);
        await page.ConfirmCacheReadCommand.ExecuteAsync(null);
        Assert.Equal("已就绪", page.IslandCacheStatus);
        Assert.True(page.CanStart);
        page.SelectedPatrolModeIndex = 0;
        Assert.False(page.RequiresIsland);
    }

    [Theory]
    [InlineData(1, FishingPatrolMode.Coastal, NavCase.FishCoast, "ShorelineCoastal")]
    [InlineData(2, FishingPatrolMode.Inland, NavCase.FishInland, "ShorelineInland")]
    public async Task PatrolGuardsAndRequestsUseSelectedIsland(int index, FishingPatrolMode mode,
        NavCase expected, string legacy)
    {
        var config = new ConfigStub();
        using var models = new YoloModelManager();
        using var service = new AutoFishingService(config, new GameProcessDetector(config), models,
            NullLogger<AutoFishingService>.Instance);
        var page = new AutoFishingPageViewModel(service, IslandCacheSessionTest.Session()) { SelectedPatrolModeIndex = index };
        Assert.Equal(mode, service.PatrolMode);
        Assert.Equal(mode, FishingPatrolModeExtensions.FromConfig(legacy));
        Assert.Equal(NameplateColor.White, config.Config.General.NameplateColor);
        await page.StartFishingCommand.ExecuteAsync(null);
        Assert.Contains("读取本地缓存", page.StatusMessage);
        Assert.False(service.IsRunning);
        Assert.Contains("读取本地缓存", await service.StartAsync());
        Assert.Contains("鱼影模型", AutoFishingService.PatrolBlockReason(mode, true, false));
        Assert.Null(AutoFishingService.PatrolBlockReason(mode, true, true));

        var (grid, _) = Fixture.Terrace();
        var map = new IslandMap(grid, DateTime.UtcNow, []);
        var run = map.CreateRun(mode.NavigationCase());
        Assert.Equal(expected, run.Case);
        Assert.Equal(RunMode.Live, run.Mode);
        Assert.Equal(grid.Metadata.Key.Id, run.MapId);
        Assert.Same(grid, await run.PreparedSource!.LoadAsync(run.MapId, default));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await map.LoadAsync("other"));
    }

    private sealed class ConfigStub : IConfigService
    {
        public AppConfig Config { get; } = new();
        public void Save() { }
        public void Reload() { }
    }
}
