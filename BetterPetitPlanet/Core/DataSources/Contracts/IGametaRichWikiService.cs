using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.Core.DataSources.Contracts;

/// <summary>
/// 面向 Gameta 星布谷地四大核心百科模块（菜谱、友邻、星海地图、鲜花杂交）的富数据服务契约。
/// </summary>
public interface IGametaRichWikiService
{
    Task<GametaRecipesCatalog> GetRecipesAsync(bool forceRefresh = false, CancellationToken ct = default);
    Task<GametaRecipeDetail?> GetRecipeDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default);

    Task<GametaNeighborsCatalog> GetNeighborsAsync(bool forceRefresh = false, CancellationToken ct = default);
    Task<GametaNeighborDetail?> GetNeighborDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default);

    Task<GametaStarseaCatalog> GetStarseaZonesAsync(bool forceRefresh = false, CancellationToken ct = default);

    Task<GametaFlowerBreedingCatalog> GetFlowerBreedingAsync(bool forceRefresh = false, CancellationToken ct = default);

    Task<GametaCollectionCatalog> GetCollectionCatalogAsync(string kind, bool forceRefresh = false, CancellationToken ct = default);
    Task<GametaCollectionDetail?> GetCollectionDetailAsync(string kind, string slug, bool forceRefresh = false, CancellationToken ct = default);
}
