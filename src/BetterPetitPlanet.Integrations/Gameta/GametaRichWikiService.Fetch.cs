using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaRichWikiService
{
    private static readonly JsonSerializerOptions CacheJSONOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private async Task<string> FetchStringWithRetryAsync(string url, CancellationToken ct)
    {
        Exception? lastEx = null;
        for (int i = 0; i < 3; i++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Accept-Language", _options.Locale);
                using var resp = await _HTTPClient.SendAsync(request, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lastEx = ex;
                if (i < 2) await Task.Delay(300 * (i + 1), ct).ConfigureAwait(false);
            }
        }

        throw lastEx ?? new HttpRequestException($"Failed to fetch {url}");
    }

    private async Task<string?> FetchStringOrNullAsync(string url, CancellationToken ct)
    {
        try
        {
            return await FetchStringWithRetryAsync(url, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
    }

    private bool IsFresh(DateTimeOffset updatedAt) => _clock.GetUtcNow() - updatedAt <= _cacheTTL;

    private async Task<T?> TryReadCacheAsync<T>(string fileName, CancellationToken ct) where T : class
    {
        try
        {
            string path = _cache.AppPath(fileName);
            if (!File.Exists(path)) return null;
            string json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(json, CacheJSONOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogDebug("Gameta.CacheUnavailable ErrorType={ErrorType}", error.GetType().Name);
            return null;
        }
    }

    private async Task WriteCacheAsync<T>(string fileName, T data, CancellationToken ct)
    {
        try
        {
            string path = _cache.AppPath(fileName);
            ct.ThrowIfCancellationRequested();
            await Task.Run(() => JSONStorage.Write(path, data, CacheJSONOptions), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("Gameta.CacheWriteFailed ErrorType={ErrorType}", ex.GetType().Name);
        }
    }
}
