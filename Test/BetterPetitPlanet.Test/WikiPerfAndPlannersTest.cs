using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.Core.Flowers;
using BetterPetitPlanet.Core.Helper;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class WikiPerfAndPlannersTest
{
    private sealed class FakeGametaRichWikiService : IGametaRichWikiService
    {
        private readonly GametaRecipesCatalog _recipesCatalog;

        public Func<CancellationToken, Task>? BeforeLoad { get; set; }
        public FakeGametaRichWikiService(IReadOnlyList<GametaRecipeSummary> recipes, GametaRecipeGroup[]? groups = null)
        {
            _recipesCatalog = new GametaRecipesCatalog(
                Groups: groups ??
                [
                    new GametaRecipeGroup("soup", "汤类", recipes.Count(r => r.GroupSlug == "soup"), string.Empty),
                    new GametaRecipeGroup("main", "主菜", recipes.Count(r => r.GroupSlug == "main"), string.Empty)
                ],
                Recipes: recipes,
                UpdatedAt: DateTimeOffset.UtcNow,
                FromCache: true);
        }

        public async Task<GametaRecipesCatalog> GetRecipesAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            if (BeforeLoad is not null) await BeforeLoad(ct);
            return _recipesCatalog;
        }

        public Task<GametaRecipeDetail?> GetRecipeDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult<GametaRecipeDetail?>(null);

        public Task<GametaNeighborsCatalog> GetNeighborsAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new GametaNeighborsCatalog([], DateTimeOffset.UtcNow, true));

        public Task<GametaNeighborDetail?> GetNeighborDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult<GametaNeighborDetail?>(null);

        public Task<GametaStarseaCatalog> GetStarseaZonesAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new GametaStarseaCatalog([], DateTimeOffset.UtcNow, true));

        public Task<GametaFlowerBreedingCatalog> GetFlowerBreedingAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new GametaFlowerBreedingCatalog(string.Empty, [], DateTimeOffset.UtcNow, true));

        public Task<GametaCollectionCatalog> GetCollectionCatalogAsync(string kind, bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new GametaCollectionCatalog(kind, kind, string.Empty, [], [], DateTimeOffset.UtcNow, true));

        public Task<GametaCollectionDetail?> GetCollectionDetailAsync(string kind, string slug, bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult<GametaCollectionDetail?>(null);
    }

    private static (RecipesPageViewModel Vm, string TempDir) CreateRecipesVm(IReadOnlyList<GametaRecipeSummary> recipes)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bpp_agent2_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var unlockStore = new WikiUnlockStore(Path.Combine(tempDir, "unlocks.json"));
        var displaySettings = new WikiDisplaySettingsStore(Path.Combine(tempDir, "display.json"));
        var vm = new RecipesPageViewModel(new FakeGametaRichWikiService(recipes), unlockStore, displaySettings);
        return (vm, tempDir);
    }

    private static IReadOnlyList<GametaRecipeSummary> BuildSampleRecipes() =>
    [
        new GametaRecipeSummary(
            Slug: "tomato-egg-soup",
            Name: "番茄蛋花汤",
            GroupSlug: "soup",
            GroupName: "汤类",
            TypeName: "汤品",
            CardBgUrl: "https://example.invalid/rcard_2.webp",
            DishImageUrl: string.Empty,
            Ingredients:
            [
                new GametaRecipeIngredient("番茄", 1, string.Empty),
                new GametaRecipeIngredient("鸡蛋", 1, string.Empty)
            ],
            EffectName: "恢复体力",
            EffectIconUrl: string.Empty),
        new GametaRecipeSummary(
            Slug: "tomato-lobster-bisque",
            Name: "番茄龙虾汤",
            GroupSlug: "soup",
            GroupName: "汤类",
            TypeName: "汤品",
            CardBgUrl: "https://example.invalid/rcard_4.webp",
            DishImageUrl: string.Empty,
            Ingredients:
            [
                new GametaRecipeIngredient("番茄(顶级)", 1, string.Empty),
                new GametaRecipeIngredient("鸡蛋", 1, string.Empty),
                new GametaRecipeIngredient("龙虾(特优)", 1, string.Empty)
            ],
            EffectName: "加速采集",
            EffectIconUrl: string.Empty),
        new GametaRecipeSummary(
            Slug: "simple-omelette",
            Name: "嫩滑煎蛋",
            GroupSlug: "main",
            GroupName: "主菜",
            TypeName: "热菜",
            CardBgUrl: "https://example.invalid/rcard_3.webp",
            DishImageUrl: string.Empty,
            Ingredients:
            [
                new GametaRecipeIngredient("鸡蛋", 2, string.Empty)
            ],
            EffectName: "无效果",
            EffectIconUrl: string.Empty),
        new GametaRecipeSummary(
            Slug: "seafood-feast",
            Name: "海鲜拼盘",
            GroupSlug: "main",
            GroupName: "主菜",
            TypeName: "热菜",
            CardBgUrl: "https://example.invalid/rcard_4.webp",
            DishImageUrl: string.Empty,
            Ingredients:
            [
                new GametaRecipeIngredient("龙虾", 1, string.Empty),
                new GametaRecipeIngredient("扇贝", 1, string.Empty),
                new GametaRecipeIngredient("海带", 1, string.Empty)
            ],
            EffectName: "幸运提升",
            EffectIconUrl: string.Empty)
    ];

    [Fact]
    public async Task RecipeSyncBatchesAllCategoriesAndCombinesFilters()
    {
        string[] names = ["简单菜", "招牌菜", "宴客菜", "秘方", "奇迹盛宴", "神秘的菜"];
        int[] counts = [53, 43, 32, 26, 8, 4];
        var groups = names.Select((n, i) => new GametaRecipeGroup($"group-{i}", n, counts[i], "")).ToArray();
        var cards = groups.SelectMany(g => Enumerable.Range(0, g.Count).Select(i => new GametaRecipeSummary(
            $"{g.Slug}-{i}", $"菜{i}", g.Slug, g.Name, "炒菜", $"rcard_{2 + i % 3}", "", [], i % 2 == 0 ? "加速" : "", ""))).ToArray();
        var service = new FakeGametaRichWikiService(cards, groups);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WikiUnlockStore(Path.Combine(dir.FullName, "unlocks.json"));
            store.SetRecipeUnlocked(cards[0].Slug, true);
            var vm = new RecipesPageViewModel(service, store, new WikiDisplaySettingsStore(Path.Combine(dir.FullName, "display.json")));
            int resets = 0;
            void Changed(object? sender, NotifyCollectionChangedEventArgs e)
            {
                Assert.Equal(NotifyCollectionChangedAction.Reset, e.Action);
                resets++;
            }
            vm.GroupTabs.CollectionChanged += Changed;
            vm.FilteredRecipes.CollectionChanged += Changed;
            vm.RecipeRows.CollectionChanged += Changed;
            vm.VisiblePantryIngredients.CollectionChanged += Changed;
            await vm.EnsureInitializedAsync();
            Assert.Equal(4, resets);
            Assert.Equal(166, vm.ActualRecipeCount);
            foreach (var tab in vm.GroupTabs.Skip(1))
            {
                vm.SelectGroupCommand.Execute(tab);
                Assert.Equal(counts[Array.IndexOf(names, tab.Name)], vm.ActualRecipeCount);
                Assert.Equal(tab.Count, vm.ActualRecipeCount);
                Assert.All(vm.FilteredRecipes.Skip(1), c => Assert.Equal(tab.Slug, c.GroupSlug));
            }
            vm.SelectGroupCommand.Execute(vm.GroupTabs[1]);
            vm.OnlyWithEffect = true;
            vm.SetUnlockFilterCommand.Execute("Locked");
            vm.CycleSortModeCommand.Execute(null);
            Assert.Equal(26, vm.ActualRecipeCount);
            Assert.True(vm.FilteredRecipes.Skip(1).Select(c => c.QualityRank).SequenceEqual(
                vm.FilteredRecipes.Skip(1).Select(c => c.QualityRank).Order()));
            vm.SetUnlockFilterCommand.Execute("Unlocked");
            Assert.Equal(1, vm.ActualRecipeCount);
            resets = 0;
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.BeforeLoad = async ct =>
            {
                started.TrySetResult(SynchronizationContext.Current is null);
                await Task.Delay(Timeout.Infinite, ct);
            };
            var sync = vm.SyncCommand.ExecuteAsync(null);
            Assert.True(await started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(vm.IsSyncing);
            Assert.False(vm.SyncCommand.CanExecute(null));
            vm.SyncCommand.Cancel();
            await sync;
            Assert.False(vm.IsLoading);
            Assert.Equal(0, resets);
            service.BeforeLoad = null;
            await vm.SyncCommand.ExecuteAsync(null);
            Assert.Equal(0, resets); // unchanged content keeps the same WPF visuals
            Assert.Equal(1, vm.ActualRecipeCount);
            vm.SetUnlockFilterCommand.Execute("All");
            vm.OnlyWithEffect = false;
            vm.SelectGroupCommand.Execute(vm.GroupTabs[0]);
            Assert.Equal(166, vm.ActualRecipeCount);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RangeObservableCollection_ReplaceRange_FiresSingleResetNotification()
    {
        var collection = new RangeObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        collection.ReplaceRange(Enumerable.Range(1, 167));

        Assert.Equal(167, collection.Count);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
    }

    [Fact]
    public void CardRow_BuildRowsAndComputeColumns_GroupsItemsCorrectly()
    {
        int cols = CardRow<int>.ComputeColumns(availableWidth: 920, minItemWidth: 276, horizontalGap: 10, maxColumns: 5);
        Assert.Equal(3, cols);

        var rows = CardRow<int>.BuildRows(Enumerable.Range(1, 10).ToList(), cols);
        Assert.Equal(4, rows.Count);
        Assert.Equal(3, rows[0].Items.Count);
        Assert.Single(rows[3].Items);
        Assert.Equal(3, rows[3].ColumnCount);
    }

    [Fact]
    public async Task RecipesSearchDebounce_RapidTypingCancelsIntermediateExecutions()
    {
        var (vm, tempDir) = CreateRecipesVm(BuildSampleRecipes());
        try
        {
            vm.SearchDebounceMs = 80;
            vm.ClearDebounceMs = 30;
            await vm.EnsureInitializedAsync();
            int baselineRuns = vm.FilterExecutionCount;

            vm.SearchKeyword = "番";
            await Task.Delay(20);
            vm.SearchKeyword = "番茄";
            await Task.Delay(20);
            vm.SearchKeyword = "番茄龙虾";

            await Task.Delay(160);

            Assert.Equal(baselineRuns + 1, vm.FilterExecutionCount);
            Assert.Equal(1, vm.ActualRecipeCount);
            Assert.Equal("tomato-lobster-bisque", vm.FilteredRecipes[1].Slug);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RecipesSearchDebounce_ClearRestoresAllInSingleCollectionNotification()
    {
        var (vm, tempDir) = CreateRecipesVm(BuildSampleRecipes());
        try
        {
            vm.SearchDebounceMs = 40;
            vm.ClearDebounceMs = 20;
            await vm.EnsureInitializedAsync();

            vm.SearchKeyword = "龙虾";
            await Task.Delay(100);
            Assert.Equal(2, vm.ActualRecipeCount);

            int collectionEvents = 0;
            vm.FilteredRecipes.CollectionChanged += (_, _) => collectionEvents++;

            vm.SearchKeyword = string.Empty;
            await Task.Delay(80);

            Assert.Equal(4, vm.ActualRecipeCount);
            Assert.Equal(1, collectionEvents);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PantryReverseLookup_ExtractsNormalizedIngredientsSortedByFrequency()
    {
        var (vm, tempDir) = CreateRecipesVm(BuildSampleRecipes());
        try
        {
            await vm.EnsureInitializedAsync();

            // 鸡蛋出现 3 次，番茄(含顶级归一化)出现 2 次，龙虾(含特优归一化)出现 2 次
            Assert.True(vm.VisiblePantryIngredients.Count >= 5);
            Assert.Equal("鸡蛋", vm.VisiblePantryIngredients[0].Name);
            Assert.Equal(3, vm.VisiblePantryIngredients[0].UsageCount);

            var tomato = vm.VisiblePantryIngredients.FirstOrDefault(i => i.Name == "番茄");
            Assert.NotNull(tomato);
            Assert.Equal(2, tomato!.UsageCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PantryReverseLookup_OrdersReadyFirstThenMissingOneAndStacksWithFilters()
    {
        var (vm, tempDir) = CreateRecipesVm(BuildSampleRecipes());
        try
        {
            await vm.EnsureInitializedAsync();
            vm.IsPantryMode = true;
            vm.SetPantryIngredientSelected("番茄", true);
            vm.SetPantryIngredientSelected("鸡蛋", true);

            // 可立即制作：番茄蛋花汤(2食材)、嫩滑煎蛋(1食材)；缺1种：番茄龙虾汤(缺龙虾)；海鲜拼盘缺3种被过滤
            var matched = vm.FilteredRecipes.Where(c => c.IsRecipeCard).ToList();
            Assert.Equal(3, matched.Count);
            Assert.Equal(2, vm.PantryReadyCount);
            Assert.Equal(1, vm.PantryMissingOneCount);

            Assert.True(matched[0].IsPantryReady);
            Assert.True(matched[1].IsPantryReady);
            Assert.True(matched[2].IsPantryMissingOne);
            Assert.Equal("tomato-lobster-bisque", matched[2].Slug);
            Assert.Equal("龙虾", matched[2].MissingIngredientName);
            Assert.Equal("缺: 龙虾", matched[2].PantryStatusLabel);

            // 与“仅看有效果”叠加：嫩滑煎蛋无效果被过滤，仅剩 番茄蛋花汤(可做) + 番茄龙虾汤(缺龙虾)
            vm.OnlyWithEffect = true;
            var withEffect = vm.FilteredRecipes.Where(c => c.IsRecipeCard).ToList();
            Assert.Equal(2, withEffect.Count);
            Assert.Equal("tomato-egg-soup", withEffect[0].Slug);
            Assert.Equal("tomato-lobster-bisque", withEffect[1].Slug);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FlowerHybridizationCalculator_LoadDefault_LoadsExternalJsonRulesViaAppPathResolver()
    {
        string? resolvedPath = FlowerHybridizationCalculator.ResolveDefaultRulesPath();
        Assert.NotNull(resolvedPath);
        Assert.True(File.Exists(resolvedPath));

        var calc = FlowerHybridizationCalculator.LoadDefault();
        Assert.True(calc.Species.Count >= 13);

        var rose = calc.GetSpecies("rose");
        Assert.NotNull(rose);
        var pinkRecipe = calc.FindRecipe("rose", "red", "white");
        Assert.NotNull(pinkRecipe);
        Assert.Contains(pinkRecipe!.Outputs, o => o.ColorId == "pink" && o.Probability > 0);
    }

    [Fact]
    public void FlowerHybridizationCalculator_AnalyzeGrid_CountsValidChecksAndRespectsObstacles()
    {
        var calc = FlowerHybridizationCalculator.LoadDefault();
        var grid = new GardenGrid(4, 4);

        // (1,1)=红玫瑰, (1,2)=白玫瑰 -> 彼此相邻，共同相邻空位为 (0,1),(0,2),(2,1),(2,2) 共 4 格
        grid.SetFlower(1, 1, "rose", "red");
        grid.SetFlower(1, 2, "rose", "white");

        var full = calc.AnalyzeGrid(grid, targetSpeciesId: "rose", targetColorId: "pink");
        Assert.Equal(2, full.OccupiedFlowerCount);
        Assert.Equal(4, full.TotalBreedingChecks);
        Assert.True(full.IsStrictContaminationFree);
        Assert.Equal(2.0, full.TargetExpectedYield, precision: 4);

        // 在 (0,1) 放置障碍后，共同相邻空位降为 3 格
        grid.SetObstacle(0, 1);
        var withObstacle = calc.AnalyzeGrid(grid, targetSpeciesId: "rose", targetColorId: "pink");
        Assert.Equal(1, withObstacle.ObstacleCount);
        Assert.Equal(3, withObstacle.TotalBreedingChecks);
        Assert.Equal(1.5, withObstacle.TargetExpectedYield, precision: 4);
    }

    [Fact]
    public void FlowerHybridizationCalculator_Staggered2x10Preset_IsStrictlyContaminationFree()
    {
        var calc = FlowerHybridizationCalculator.LoadDefault();
        var grid = new GardenGrid(6, 6);

        FlowerHybridizationCalculator.ApplyStaggered2x10Preset(grid, "rose", "red", "white");
        var analysis = calc.AnalyzeGrid(grid, targetSpeciesId: "rose", targetColorId: "pink");

        Assert.Equal(4, grid.Rows);
        Assert.Equal(10, grid.Columns);
        Assert.Equal(10, analysis.OccupiedFlowerCount);
        Assert.Equal(18, analysis.TotalBreedingChecks);
        Assert.Equal(0, analysis.ContaminationCellCount);
        Assert.True(analysis.IsStrictContaminationFree);
        Assert.Empty(analysis.ConflictingFlowerCoords);
        Assert.Equal(5.0, analysis.TargetExpectedYield, precision: 4);
    }

    [Fact]
    public void FlowerHybridizationCalculator_AdjacentSameColorParents_DetectsContaminationConflict()
    {
        var calc = FlowerHybridizationCalculator.LoadDefault();
        var grid = new GardenGrid(4, 4);

        // 目标为粉玫瑰(红+白)，但 (1,1) 与 (1,2) 两朵红玫瑰紧邻，会产生黑玫瑰串色
        grid.SetFlower(1, 1, "rose", "red");
        grid.SetFlower(1, 2, "rose", "red");
        grid.SetFlower(2, 2, "rose", "white");

        var analysis = calc.AnalyzeGrid(grid, targetSpeciesId: "rose", targetColorId: "pink");

        Assert.False(analysis.IsStrictContaminationFree);
        Assert.True(analysis.ContaminationCellCount > 0);
        Assert.Contains(new GridCoord(1, 1), analysis.ConflictingFlowerCoords);
        Assert.Contains(new GridCoord(1, 2), analysis.ConflictingFlowerCoords);

        // 空位 (0,1) 仅受 (1,1)+(1,2) 红+红影响，应标记串色并包含 black
        Assert.True(analysis.EmptyCells.TryGetValue(new GridCoord(0, 1), out var cellInfo));
        Assert.True(cellInfo!.HasContaminationWarning);
        Assert.Contains("black", cellInfo.ContaminatingColorIds);
    }
}
