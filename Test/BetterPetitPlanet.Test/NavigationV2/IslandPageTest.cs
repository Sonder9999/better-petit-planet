using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.Test.NavigationV2;

public class IslandPageTest
{
    [Fact]
    public async Task DismissedConsentCannotStartARead()
    {
        var page = new MinimapNavigationPageViewModel(IslandCacheSessionTest.Session());
        await page.ReadCommand.ExecuteAsync(null);
        Assert.True(page.Confirming);
        page.CancelCommand.Execute(null);
        await page.ConfirmCommand.ExecuteAsync(null);
        Assert.False(page.State.Consented);
        Assert.True(page.CanRead);
        Assert.False(page.CanRefresh);
    }

    [Fact]
    public async Task RefreshReusesConsentAndUpdatesSummary()
    {
        int calls = 0;
        var session = new IslandCacheSessionService(_ => { calls++; return IslandCacheSessionTest.Map(); }, new());
        var page = new MinimapNavigationPageViewModel(session);
        await page.ReadCommand.ExecuteAsync(null);
        await page.ConfirmCommand.ExecuteAsync(null);
        Assert.True(page.CanRefresh);
        Assert.False(page.CanRead);
        Assert.Equal("L0  L1  L2", page.Elevations);
        Assert.Equal("1", page.FishingCount);
        Assert.Equal("1", page.TreeCount);
        await page.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, calls);
        Assert.False(page.Confirming);
    }

    [Fact]
    public void PreviewDefaultsToAllOverlays()
    {
        var page = new MinimapNavigationPageViewModel(IslandCacheSessionTest.Session());
        Assert.Equal(new[] { "全部", "L0", "L1", "L2" }, page.Layers);
        Assert.Equal(0, page.LayerIndex);
        Assert.True(page.ShowFishing && page.ShowTrees && page.ShowTrail);
        Assert.Null(page.Preview);
    }

    [Fact]
    public async Task OtherPageConsentIsVisibleOnFirstVisit()
    {
        var session = IslandCacheSessionTest.Session();
        var page = new MinimapNavigationPageViewModel(session);
        var beach = new BeachcombingPageViewModel(new StubBeachcombingService(), session)
        { PatrolRoute = BeachcombingPatrolRoutes.CoastalLoopRouteLabel };
        await beach.RequestCacheReadCommand.ExecuteAsync(null);
        await beach.ConfirmCacheReadCommand.ExecuteAsync(null);
        Assert.True(page.HasMap);
        Assert.True(page.CanRefresh);
        Assert.True(beach.CanStart);
    }

    [Fact]
    public void CompactFishingLabelsKeepTheOriginalStrategyValues()
    {
        var service = new StubAutoFishingService();
        var page = new AutoFishingPageViewModel(service, IslandCacheSessionTest.Session());
        Assert.Equal(6, page.FishingModes.Select(m => m.Label).Distinct().Count());
        foreach (var option in page.FishingModes)
        {
            Assert.InRange(option.Label.Length, 2, 6);
            page.FishingMode = option.Value;
            Assert.Equal(option.Value, service.FishingMode);
        }
    }

    [Fact]
    public async Task LeavingPatrolCancelsPendingNotice()
    {
        var session = IslandCacheSessionTest.Session();
        var fishing = new AutoFishingPageViewModel(new StubAutoFishingService(), session)
        { SelectedPatrolModeIndex = 1 };
        await fishing.RequestCacheReadCommand.ExecuteAsync(null);
        fishing.SelectedPatrolModeIndex = 0;
        Assert.False(fishing.ShowReadNotice);
        Assert.True(fishing.CanStart);
        Assert.False(session.State.Consented);
    }
}
