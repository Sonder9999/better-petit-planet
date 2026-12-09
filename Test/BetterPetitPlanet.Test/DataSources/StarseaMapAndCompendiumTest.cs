using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Xunit;

namespace BetterPetitPlanet.Test.DataSources;

public sealed class StarseaMapAndCompendiumTest : IDisposable
{
    private readonly string _tempDir;

    public StarseaMapAndCompendiumTest()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "bpp_starsea_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    private static GametaStarseaCatalog CreateSampleCatalog()
    {
        var islet1 = new GametaStarseaIslet(
            Id: 1,
            Slug: "islet-alpha",
            Name: "星光岛",
            Style: "群岛",
            PinIconUrl: "https://example.com/pin1.png",
            PhotoUrl: "https://example.com/photo1.png",
            XPercent: 25,
            YPercent: 30,
            OpenTiming: "全天开放",
            Specialties:
            [
                new GametaStarseaAssetBadge("石英", "https://example.com/q.png", 1),
                new GametaStarseaAssetBadge("芒果", "https://example.com/m.png", 0),
                new GametaStarseaAssetBadge("铁矿石", "https://example.com/fe.png", 1),
                new GametaStarseaAssetBadge("龙血树", "https://example.com/dragon.png", 0),
                new GametaStarseaAssetBadge("奇异蓝莓", "https://example.com/berry.png", 2)
            ],
            CreatureGroups:
            [
                new GametaStarseaCreatureGroup(
                    "海鱼",
                    [
                        new GametaStarseaAssetBadge("小丑鱼", "https://example.com/clown.png", 0),
                        new GametaStarseaAssetBadge("黑鲔", "https://example.com/tuna.png", 2)
                    ]),
                new GametaStarseaCreatureGroup(
                    "昆虫",
                    [
                        new GametaStarseaAssetBadge("独角仙", "https://example.com/beetle.png", 1)
                    ])
            ],
            SkillGroups: []);

        var islet2 = new GametaStarseaIslet(
            Id: 2,
            Slug: "islet-beta",
            Name: "月影岛",
            Style: "秘境",
            PinIconUrl: "https://example.com/pin2.png",
            PhotoUrl: "https://example.com/photo2.png",
            XPercent: 60,
            YPercent: 55,
            OpenTiming: "夜晚开放",
            Specialties:
            [
                new GametaStarseaAssetBadge("石英", "https://example.com/q.png", 1),
                new GametaStarseaAssetBadge("银杏树", "https://example.com/ginkgo.png", 0)
            ],
            CreatureGroups:
            [
                new GametaStarseaCreatureGroup(
                    "海鱼",
                    [
                        new GametaStarseaAssetBadge("小丑鱼", "https://example.com/clown.png", 0)
                    ])
            ],
            SkillGroups: []);

        var islet3 = new GametaStarseaIslet(
            Id: 3,
            Slug: "islet-gamma",
            Name: "晨露岛",
            Style: "平原",
            PinIconUrl: "https://example.com/pin3.png",
            PhotoUrl: "https://example.com/photo3.png",
            XPercent: 80,
            YPercent: 20,
            OpenTiming: "清晨开放",
            Specialties:
            [
                new GametaStarseaAssetBadge("竹子", "https://example.com/bamboo.png", 0)
            ],
            CreatureGroups: [],
            SkillGroups: []);

        var zone = new GametaStarseaZone(
            Code: "H83",
            Slug: "h83",
            Name: "禾夏H83区",
            ShortName: "禾夏H83",
            StationImageUrl: "https://example.com/station.png",
            MapImageUrl: "https://example.com/map.png",
            MapWidth: 420,
            MapHeight: 403,
            Encounters: [],
            Islets: [islet1, islet2, islet3]);

        return new GametaStarseaCatalog([zone], DateTimeOffset.UtcNow, FromCache: true);
    }

    [Fact]
    public void FilterAndPrioritize_HidesCommonBasicAndPrioritizesUncollected()
    {
        var badges = new[]
        {
            new GametaStarseaAssetBadge("石英", "", 1),
            new GametaStarseaAssetBadge("铁矿石", "", 1),
            new GametaStarseaAssetBadge("芒果", "", 0),
            new GametaStarseaAssetBadge("龙血树", "", 0),
            new GametaStarseaAssetBadge("奇异蓝莓", "", 2),
            new GametaStarseaAssetBadge("银杏树", "", 0)
        };

        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "奇异蓝莓" };

        var (visible, hiddenCollected, hiddenCommon) = StarseaCompendiumHelper.FilterAndPrioritize(
            badges,
            collected.Contains,
            hideCollected: false,
            hideCommonBasic: true);

        Assert.Equal(3, hiddenCommon);
        Assert.Equal(0, hiddenCollected);
        Assert.Equal(["龙血树", "银杏树", "奇异蓝莓"], visible.Select(b => b.Name).ToArray());

        var (uncollectedOnly, hiddenCol2, hiddenCom2) = StarseaCompendiumHelper.FilterAndPrioritize(
            badges,
            collected.Contains,
            hideCollected: true,
            hideCommonBasic: true);

        Assert.Equal(3, hiddenCom2);
        Assert.Equal(1, hiddenCol2);
        Assert.Equal(["龙血树", "银杏树"], uncollectedOnly.Select(b => b.Name).ToArray());
    }

    [Fact]
    public void WikiUnlockStore_PersistsCollectedItemsAcrossReload()
    {
        string path = Path.Combine(_tempDir, "wiki_unlocks.json");
        var store = new WikiUnlockStore(path);

        var events = new List<(string Kind, string Key, bool Value)>();
        store.UnlockChanged += (k, key, v) => events.Add((k, key, v));

        store.SetItemCollected("黑鲔", true);
        int batchCount = store.SetItemsCollected(["石英", "芒果", "黑鲔"], true);

        Assert.Equal(2, batchCount);
        Assert.Equal(3, store.CollectedItemCount);
        Assert.True(store.IsItemCollected("黑鲔"));
        Assert.Equal(3, events.Count);

        var reloaded = new WikiUnlockStore(path);
        Assert.True(reloaded.IsItemCollected("黑鲔"));
        Assert.True(reloaded.IsItemCollected("石英"));
        Assert.True(reloaded.IsItemCollected("芒果"));
        Assert.False(reloaded.IsItemCollected("龙血树"));
    }

    [Fact]
    public async Task StarseaMapViewModel_PreviewInRightPanel_CycleNavigation_AndCompendiumSync()
    {
        var catalog = CreateSampleCatalog();
        var fakeService = new FakeRichWikiService(catalog);
        var unlockStore = new WikiUnlockStore(Path.Combine(_tempDir, "unlocks.json"));
        var displaySettings = new WikiDisplaySettingsStore(Path.Combine(_tempDir, "display.json"));
        string? navigatedKey = null;

        var vm = new StarseaMapPageViewModel(fakeService, unlockStore, displaySettings, key => navigatedKey = key);
        await vm.EnsureInitializedAsync();

        Assert.Equal(3, vm.CurrentIslets.Count);
        Assert.False(vm.IsDetailOpen);
        Assert.False(vm.IsRightPanelPreviewOpen);

        // 1. 点击地图图标 → 在右侧面板预览，不直接跳转全屏详情
        vm.PreviewIsletCommand.Execute(catalog.Zones[0].Islets[0]);
        Assert.True(vm.IsRightPanelPreviewOpen);
        Assert.False(vm.IsDetailOpen);
        Assert.Equal("星光岛", vm.SelectedIslet?.Name);

        // 默认开启「跳过常见基础物产」：石英、芒果、铁矿石被跳过，只剩 龙血树 + 奇异蓝莓
        Assert.Equal(2, vm.SelectedSpecialties.Count);
        Assert.Equal("奇异蓝莓", vm.SelectedSpecialties[0].Name); // 高稀有度优先
        Assert.Equal("龙血树", vm.SelectedSpecialties[1].Name);

        // 2. 点击物产徽章标记已收录 → 未收录项自动排到前面，且岛屿待收录计数同步减少
        int beforeUncollected = vm.CurrentIslets[0].UncollectedCount;
        vm.ToggleItemCollectedCommand.Execute(vm.SelectedSpecialties[0]); // 标记奇异蓝莓已收录
        Assert.True(unlockStore.IsItemCollected("奇异蓝莓"));
        Assert.Equal("龙血树", vm.SelectedSpecialties[0].Name); // 未收录优先
        Assert.Equal("奇异蓝莓", vm.SelectedSpecialties[1].Name);
        Assert.Equal(beforeUncollected - 1, vm.CurrentIslets[0].UncollectedCount);

        // 3. 展开完整详情 + 左下角/右下角快速切换岛屿（支持循环）
        vm.OpenSelectedIsletDetailCommand.Execute(null);
        Assert.True(vm.IsDetailOpen);
        Assert.Equal("1 / 3", vm.CurrentIsletPositionLabel);
        Assert.Contains("晨露岛", vm.PrevIsletButtonLabel);
        Assert.Contains("月影岛", vm.NextIsletButtonLabel);

        vm.SelectNextIsletCommand.Execute(null);
        Assert.Equal("月影岛", vm.SelectedIslet?.Name);
        Assert.Equal("2 / 3", vm.CurrentIsletPositionLabel);

        vm.SelectPreviousIsletCommand.Execute(null);
        vm.SelectPreviousIsletCommand.Execute(null);
        Assert.Equal("晨露岛", vm.SelectedIslet?.Name);
        Assert.Equal("3 / 3", vm.CurrentIsletPositionLabel);

        // 4. 勾选已解锁 → 同步到 CurrentIslets 与持久化存储
        vm.IsSelectedIsletUnlocked = true;
        Assert.True(vm.CurrentIslets[2].IsUnlocked);
        Assert.True(unlockStore.IsIsletUnlocked("islet-gamma"));

        // 5. 快捷跳转物产图鉴
        vm.OpenCompendiumCommand.Execute(null);
        Assert.Equal("Compendium", navigatedKey);
    }

    [Fact]
    public async Task CompendiumViewModel_AggregatesDeduplicatesAndFilters()
    {
        var catalog = CreateSampleCatalog();
        var fakeService = new FakeRichWikiService(catalog);
        var unlockStore = new WikiUnlockStore(Path.Combine(_tempDir, "unlocks_comp.json"));

        var vm = new CompendiumPageViewModel(fakeService, unlockStore);
        await vm.EnsureInitializedAsync();

        // 7 个不重复特产（石英/芒果/铁矿石/龙血树/奇异蓝莓/银杏树/竹子）+ 3 个不重复生物（小丑鱼/黑鲔/独角仙）= 10
        Assert.Equal(10, vm.FilteredItems.Count);
        Assert.Contains("0 / 10", vm.ProgressSummary);

        // 一键收录基础物产（石英、芒果、铁矿石）
        vm.MarkCommonBasicCollectedCommand.Execute(null);
        Assert.Contains("3 / 10", vm.ProgressSummary);

        // 仅看未收录
        vm.SetStatusFilterCommand.Execute(CompendiumPageViewModel.StatusUncollected);
        Assert.Equal(7, vm.FilteredItems.Count);
        Assert.All(vm.FilteredItems, i => Assert.False(i.IsCollected));

        // 按产出岛屿名搜索
        vm.SearchText = "月影岛";
        Assert.Equal(2, vm.FilteredItems.Count); // 银杏树 + 小丑鱼（石英已收录被过滤）
    }

    private sealed class FakeRichWikiService : IGametaRichWikiService
    {
        private readonly GametaStarseaCatalog _catalog;

        public FakeRichWikiService(GametaStarseaCatalog catalog) => _catalog = catalog;

        public Task<GametaStarseaCatalog> GetStarseaZonesAsync(bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult(_catalog);

        public Task<GametaRecipesCatalog> GetRecipesAsync(bool forceRefresh = false, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<GametaRecipeDetail?> GetRecipeDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<GametaNeighborsCatalog> GetNeighborsAsync(bool forceRefresh = false, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<GametaNeighborDetail?> GetNeighborDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<GametaFlowerBreedingCatalog> GetFlowerBreedingAsync(bool forceRefresh = false, CancellationToken ct = default)
            => throw new NotImplementedException();
    }
}
