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
        Assert.Equal(0, run.MaxLoops);
        Assert.Equal(Timeout.InfiniteTimeSpan, run.Timeout);
        Assert.Equal(RunMode.Live, run.Mode);
        Assert.Equal(grid.Metadata.Key.Id, run.MapId);
        Assert.Same(grid, await run.PreparedSource!.LoadAsync(run.MapId, default));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await map.LoadAsync("other"));
    }

    [Theory]
    [InlineData("FishInland", "Live", true)]
    [InlineData("FishCoast", "Live", true)]
    [InlineData("FishInland", "Replay", false)]
    [InlineData("CoastV2", "Live", false)]
    public void UnboundedCliIsExplicitAndLimitedToLiveFishing(string kind, string mode, bool accepted)
    {
        string json = $$"""
            { "case":"{{kind}}", "mode":"{{mode}}", "mapId":"auto", "maxLoops":0, "timeoutSeconds":0 }
            """;
        Assert.Equal(accepted, NavCaseRunner.TryParseSpec(json, true, out var run, out _));
        if (accepted) Assert.True(run!.IsContinuousFishing);
        Assert.False(NavCaseRunner.TryParseSpec(json, false, out _, out _));
    }

    [Fact]
    public void FoodPauseSurvivesPageFormattingAndReleaseFaultTakesPriority()
    {
        var page = new AutoFishingPageViewModel(new StubAutoFishingService(), IslandCacheSessionTest.Session());
        var result = new NavRunResult(Guid.NewGuid(), "Cancelled", "OutOfFood", "", 0, 0, 0, 0, null, 1);
        page.StatusMessage = AutoFishingService.PatrolStatus(result, 1);
        Assert.Equal("无食物，已暂停自动钓鱼", page.Activity);
        Assert.Equal(page.Activity, page.StateMachineStage);
        page.StatusMessage = AutoFishingService.PatrolStatus(result with { Outcome = "ReleaseFault" }, 1);
        Assert.Equal("任务中止，请检查游戏状态", page.Activity);
    }

    [Fact]
    public async Task ReturningFromSettlementRestoresPatrolStageEvenWhenCancelled()
    {
        var config = new ConfigStub();
        using var models = new YoloModelManager();
        using var service = new AutoFishingService(config, new GameProcessDetector(config), models,
            NullLogger<AutoFishingService>.Instance);
        IFishingPatrolActions actions = service;
        actions.ReportPatrolStage("收杆结算", 2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => actions.FishAtStopAsync(new(true)));
        Assert.Equal("第 2 圈 · 巡逻移动中", service.StateMachineStage);
    }

    private sealed class ConfigStub : IConfigService
    {
        public AppConfig Config { get; } = new();
        public void Save() { }
        public void Reload() { }
    }
}
