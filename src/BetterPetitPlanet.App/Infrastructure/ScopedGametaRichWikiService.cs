using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;
using Microsoft.Extensions.DependencyInjection;

namespace BetterPetitPlanet.App.Infrastructure;

/// <summary>
/// Singleton-safe bridge over the scoped <see cref="GametaRichWikiService"/> so singleton Wiki ViewModels
/// satisfy DI scope validation while still picking up the active client profile per request.
/// </summary>
public sealed class ScopedGametaRichWikiService(IServiceScopeFactory scopes) : IGametaRichWikiService
{
    public async Task<GametaRecipesCatalog> GetRecipesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetRecipesAsync(forceRefresh, ct);
    }

    public async Task<GametaRecipeDetail?> GetRecipeDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetRecipeDetailAsync(slug, forceRefresh, ct);
    }

    public async Task<GametaNeighborsCatalog> GetNeighborsAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetNeighborsAsync(forceRefresh, ct);
    }

    public async Task<GametaNeighborDetail?> GetNeighborDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetNeighborDetailAsync(slug, forceRefresh, ct);
    }

    public async Task<GametaStarseaCatalog> GetStarseaZonesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetStarseaZonesAsync(forceRefresh, ct);
    }

    public async Task<GametaFlowerBreedingCatalog> GetFlowerBreedingAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetFlowerBreedingAsync(forceRefresh, ct);
    }

    public async Task<GametaCollectionCatalog> GetCollectionCatalogAsync(string kind, bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetCollectionCatalogAsync(kind, forceRefresh, ct);
    }

    public async Task<GametaCollectionDetail?> GetCollectionDetailAsync(string kind, string slug, bool forceRefresh = false, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<GametaRichWikiService>().GetCollectionDetailAsync(kind, slug, forceRefresh, ct);
    }
}
