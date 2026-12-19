using System.Text.Json.Nodes;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaWikiDataService
{
    public async Task<WikiSyncResult> SyncCategoryAsync(
        WikiCategory category,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var (cached, isFresh) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && isFresh)
        {
            return new WikiSyncResult(category, cached.Items.Count, cached.UpdatedAt, FromCache: true);
        }

        await GetI18nCatalogAsync(ct).ConfigureAwait(false);

        try
        {
            var fetchedItems = await FetchCategoryItemsFromRemoteAsync(category, ct).ConfigureAwait(false);
            if (fetchedItems is not null)
            {
                var updatedAt = _clock();
                var envelope = new GametaCachedCategory
                {
                    Category = category,
                    UpdatedAt = updatedAt,
                    Items = fetchedItems,
                    Details = cached?.Details ?? new Dictionary<string, WikiItemDetail>(StringComparer.OrdinalIgnoreCase)
                };
                await _diskCache.WriteAsync(envelope, ct).ConfigureAwait(false);
                return new WikiSyncResult(category, fetchedItems.Count, updatedAt, FromCache: false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to sync Gameta category {Category}; attempting cache fallback.", category);
        }

        if (cached is not null)
        {
            return new WikiSyncResult(category, cached.Items.Count, cached.UpdatedAt, FromCache: true);
        }

        return new WikiSyncResult(category, 0, _clock(), FromCache: false, LocalizationKey: "Wiki.SyncUnavailable");
    }

    public async Task<IReadOnlyList<WikiItemSummary>> GetItemsAsync(
        WikiCategory category,
        string? search = null,
        CancellationToken ct = default)
    {
        var (cached, isFresh) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        if (cached is null || !isFresh)
        {
            await SyncCategoryAsync(category, forceRefresh: false, ct).ConfigureAwait(false);
            (cached, _) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        }

        IReadOnlyList<WikiItemSummary> items = cached?.Items ?? (IReadOnlyList<WikiItemSummary>)Array.Empty<WikiItemSummary>();
        if (string.IsNullOrWhiteSpace(search))
        {
            return items;
        }

        string keyword = search.Trim();
        return items
            .Where(item =>
                item.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.Slug.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.SubCategory.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.RarityOrTag.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.ShortNote.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<WikiItemDetail?> GetItemDetailAsync(
        WikiCategory category,
        string slug,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        string normalizedSlug = slug.Trim().Trim('/');
        var (cached, isFresh) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        if (isFresh && cached is not null && cached.Details.TryGetValue(normalizedSlug, out var freshDetail))
        {
            return freshDetail;
        }

        await GetI18nCatalogAsync(ct).ConfigureAwait(false);

        try
        {
            string categorySlug = GametaDiskCache.GetCategorySlug(category);
            string localizedURL = BuildDetailPayloadURL(categorySlug, normalizedSlug, useLocale: true);
            string? payloadJson = await FetchStringOrNullAsync(localizedURL, ct).ConfigureAwait(false);

            JsonObject? detailObj = ExtractPrimaryDetailObject(payloadJson);
            if (detailObj is null && !string.IsNullOrWhiteSpace(_options.Locale))
            {
                string fallbackURL = BuildDetailPayloadURL(categorySlug, normalizedSlug, useLocale: false);
                payloadJson = await FetchStringOrNullAsync(fallbackURL, ct).ConfigureAwait(false);
                detailObj = ExtractPrimaryDetailObject(payloadJson);
            }

            if (detailObj is not null)
            {
                var detail = MapItemDetail(category, normalizedSlug, detailObj);
                var envelope = cached ?? new GametaCachedCategory
                {
                    Category = category,
                    UpdatedAt = _clock(),
                    Items = new List<WikiItemSummary>(),
                    Details = new Dictionary<string, WikiItemDetail>(StringComparer.OrdinalIgnoreCase)
                };
                envelope.Details[normalizedSlug] = detail;
                try
                {
                    await _diskCache.WriteAsync(envelope, ct).ConfigureAwait(false);
                }
                catch (Exception cacheEx) when (cacheEx is not OperationCanceledException)
                {
                    _logger?.LogWarning(cacheEx, "Failed to persist Gameta detail cache for {Category}/{Slug}.", category, normalizedSlug);
                }
                return detail;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Failed to fetch Gameta item detail {Category}/{Slug}; attempting cache fallback.",
                category,
                normalizedSlug);
        }

        if (cached is not null && cached.Details.TryGetValue(normalizedSlug, out var staleDetail))
        {
            return staleDetail;
        }

        return null;
    }
}
