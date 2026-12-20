using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Gameta;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.DataSources;

public sealed class GametaRichWikiServiceTest
{
    private readonly ITestOutputHelper _output;

    public GametaRichWikiServiceTest(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task LiveFetch_AllFourModulesAndWebpImage_Succeeds()
    {
        using var service = new GametaRichWikiService();
        using var imgCache = new GametaImageCacheService();

        // 1. 菜谱列表 + 详情
        var recipes = await service.GetRecipesAsync(forceRefresh: true);
        _output.WriteLine($"Recipes: groups={recipes.Groups.Count}, total={recipes.Recipes.Count}");
        Assert.True(recipes.Groups.Count >= 5, $"Expected >= 5 recipe groups, got {recipes.Groups.Count}");
        Assert.True(recipes.Recipes.Count >= 100, $"Expected >= 100 recipes, got {recipes.Recipes.Count}");
        Assert.True(GametaRichWikiService.HasRecipeGroups(recipes));
        Assert.All(recipes.Groups, g => Assert.Equal(g.Count, recipes.Recipes.Count(r => r.GroupSlug == g.Slug)));
        var firstRecipe = recipes.Recipes.First();
        _output.WriteLine($"  First recipe: {firstRecipe.Name} ({firstRecipe.GroupName}/{firstRecipe.TypeName}) ings={firstRecipe.Ingredients.Count} dishImg={firstRecipe.DishImageUrl}");
        Assert.False(string.IsNullOrWhiteSpace(firstRecipe.DishImageUrl));

        var recipeDetail = await service.GetRecipeDetailAsync("tomato-lobster-bisque", forceRefresh: true);
        Assert.NotNull(recipeDetail);
        _output.WriteLine($"  Recipe detail: {recipeDetail!.Name}, facts={recipeDetail.Facts.Count}, ings={recipeDetail.Ingredients.Count}, fx={recipeDetail.Effects.Count}, ways={recipeDetail.ObtainWays?.Count}, levels={recipeDetail.MasteryLevels?.Count}, better={recipeDetail.BetterRecipe?.Name}");
        Assert.True(recipeDetail.Facts.Count >= 4);
        Assert.True((recipeDetail.ObtainWays?.Count ?? 0) >= 1, "Expected recipe obtain ways (conditions) to be fetched");
        Assert.True((recipeDetail.MasteryLevels?.Count ?? 0) >= 3, "Expected recipe mastery levels to be fetched");

        // 2. 友邻列表 + 详情
        var neighbors = await service.GetNeighborsAsync(forceRefresh: true);
        _output.WriteLine($"Neighbors: total={neighbors.Neighbors.Count}");
        Assert.True(neighbors.Neighbors.Count >= 10, $"Expected >= 10 neighbors, got {neighbors.Neighbors.Count}");
        var yunguo = await service.GetNeighborDetailAsync("yunguo", forceRefresh: true);
        Assert.NotNull(yunguo);
        _output.WriteLine($"  Neighbor detail: {yunguo!.Name} ({yunguo.Nickname}), bday={yunguo.Birthday}, bonds={yunguo.BondLevels.Count}, loves={yunguo.Loves.Count}, gifts={yunguo.Gifts.Count}, keeps={yunguo.Keepsakes?.Count}, journey={yunguo.JourneyGroups?.Count}, houses={yunguo.Houses?.Count}");
        Assert.True(yunguo.BondLevels.Count >= 5);
        Assert.True(yunguo.Loves.Count >= 2);
        Assert.True((yunguo.Keepsakes?.Count ?? 0) >= 3, "Expected neighbor keepsakes to be fetched");
        Assert.True((yunguo.JourneyGroups?.Count ?? 0) >= 2, "Expected neighbor journey groups to be fetched");
        Assert.True((yunguo.Houses?.Count ?? 0) >= 1, "Expected neighbor houses to be fetched");

        // 3. 星海地图
        var starsea = await service.GetStarseaZonesAsync(forceRefresh: true);
        _output.WriteLine($"Starsea: zones={starsea.Zones.Count}, totalIslets={starsea.Zones.Sum(z => z.Islets.Count)}");
        Assert.Equal(3, starsea.Zones.Count);
        Assert.All(starsea.Zones, z => Assert.True(z.Islets.Count >= 10));
        var firstZone = starsea.Zones[0];
        var firstIslet = firstZone.Islets[0];
        _output.WriteLine($"  Zone 0: {firstZone.Name}, map={firstZone.MapImageUrl}, enc={firstZone.Encounters.Count}");
        _output.WriteLine($"  Islet 0: {firstIslet.Name} ({firstIslet.XPercent},{firstIslet.YPercent}), specs={firstIslet.Specialties.Count}, creGroups={firstIslet.CreatureGroups.Count}, skills={firstIslet.SkillGroups.Count}");

        // 4. 鲜花杂交
        var breeding = await service.GetFlowerBreedingAsync(forceRefresh: true);
        _output.WriteLine($"FlowerBreeding: groups={breeding.Groups.Count}, totalTrees={breeding.Groups.Sum(g => g.Trees.Count)}");
        Assert.True(breeding.Groups.Count >= 10, $"Expected >= 10 flower breeding groups, got {breeding.Groups.Count}");
        var firstFlower = breeding.Groups[0];
        _output.WriteLine($"  Flower 0: {firstFlower.Name}, trees={firstFlower.Trees.Count}, nodes={firstFlower.Trees[0].Nodes.Count}, lines={firstFlower.Trees[0].Lines.Count}");
        Assert.True(firstFlower.Trees[0].Nodes.Count >= 3);
        Assert.True(firstFlower.Trees[0].Lines.Count >= 2);

        // 5. WebP 远端图片下载与 OpenCvSharp 解码
        var bmp = await imgCache.GetImageAsync(firstRecipe.DishImageUrl);
        Assert.NotNull(bmp);
        _output.WriteLine($"  WebP decoded OK: {bmp!.PixelWidth}x{bmp.PixelHeight}");
        Assert.True(bmp.PixelWidth > 0 && bmp.PixelHeight > 0);
    }
}
