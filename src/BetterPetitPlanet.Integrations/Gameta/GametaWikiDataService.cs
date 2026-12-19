using System.Text.Json;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaWikiDataService : IWikiDataService, IDisposable
{
    private readonly HttpClient _HTTPClient;
    private readonly GametaWikiOptions _options;
    private readonly GametaDiskCache _diskCache;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly SemaphoreSlim _messagesLock = new(1, 1);
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<GametaWikiDataService>? _logger;

    private GametaI18nCatalog? _messages;

    public GametaWikiDataService(AppPathResolver paths, GametaWikiOptions options, HttpClient client,
        TimeProvider? clock = null, ILogger<GametaWikiDataService>? logger = null)
    {
        _options = options;
        _logger = logger;
        _HTTPClient = client;
        _clock = (clock ?? TimeProvider.System).GetUtcNow;
        _diskCache = new GametaDiskCache(paths, options.CacheTTL, clock, options.CacheKey);
        int maxConcurrency = Math.Max(1, options.MaxConcurrency);
        _concurrencyGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public async Task<GametaI18nCatalog> GetI18nCatalogAsync(CancellationToken ct = default)
    {
        if (_messages is not null)
        {
            return _messages;
        }

        await _messagesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_messages is not null)
            {
                return _messages;
            }

            if (string.IsNullOrWhiteSpace(_options.MessagesPath))
            {
                _messages = GametaI18nCatalog.Empty;
                return _messages;
            }

            string url = CombineURL(_options.BaseURL, _options.MessagesPath);
            string? json = await FetchStringOrNullAsync(url, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    _messages = GametaI18nCatalog.Parse(json, _options.Locale);
                    return _messages;
                }
                catch (JsonException ex)
                {
                    _logger?.LogWarning(ex, "Failed to parse Gameta i18n messages.json.");
                }
            }

            _messages = GametaI18nCatalog.Empty;
            return _messages;
        }
        finally
        {
            _messagesLock.Release();
        }
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
        _messagesLock.Dispose();
    }
}
