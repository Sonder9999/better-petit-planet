using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.Core.DataSources.Contracts;

public interface IWikiDataService
{
    Task<IReadOnlyList<WikiItemSummary>> GetItemsAsync(WikiCategory category, string? search = null, CancellationToken ct = default);
    Task<WikiItemDetail?> GetItemDetailAsync(WikiCategory category, string slug, CancellationToken ct = default);
    Task<WikiSyncResult> SyncCategoryAsync(WikiCategory category, bool forceRefresh = false, CancellationToken ct = default);
}
