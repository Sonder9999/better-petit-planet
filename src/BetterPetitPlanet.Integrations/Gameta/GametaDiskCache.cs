using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed class GametaCachedCategory
{
    public WikiCategory Category { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<WikiItemSummary> Items { get; set; } = new();
    public Dictionary<string, WikiItemDetail> Details { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 管理 data/cache/gameta/{category}.json 磁盘 TTL 缓存，支持离线降级读取。
/// </summary>
public sealed class GametaDiskCache
{
    private static readonly JsonSerializerOptions JSONOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly AppPathResolver _cache;
    private readonly TimeSpan _TTL;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<WikiCategory, SemaphoreSlim> _categoryLocks = new();

    private SemaphoreSlim GetCategoryLock(WikiCategory category) =>
        _categoryLocks.GetOrAdd(category, static _ => new SemaphoreSlim(1, 1));

    public GametaDiskCache(AppPathResolver paths, TimeSpan TTL, TimeProvider? clock = null, string profileKey = "default")
    {
        _cache = new AppPathResolver(paths.CachePath($"gameta/{profileKey}"));
        _TTL = TTL > TimeSpan.Zero ? TTL : TimeSpan.FromHours(24);
        _clock = (clock ?? TimeProvider.System).GetUtcNow;
    }

    public string GetCategoryCachePath(WikiCategory category) => _cache.AppPath($"{GetCategorySlug(category)}.json");

    public static string GetCategorySlug(WikiCategory category)
    {
        return category switch
        {
            WikiCategory.Recipes => "recipes",
            WikiCategory.Fish => "fish",
            WikiCategory.Crops => "crops",
            WikiCategory.Flowers => "flowers",
            WikiCategory.Bugs => "bugs",
            WikiCategory.ShoreCreatures => "shore-creatures",
            WikiCategory.Neighbors => "neighbors",
            WikiCategory.Materials => "materials",
            _ => category.ToString().ToLowerInvariant()
        };
    }

    public async Task<(GametaCachedCategory? Data, bool IsFresh)> TryReadAsync(
        WikiCategory category,
        CancellationToken ct = default)
    {
        var gate = GetCategoryLock(category);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string path = GetCategoryCachePath(category);
            if (!File.Exists(path))
            {
                return (null, false);
            }

            string json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            var cached = JsonSerializer.Deserialize<GametaCachedCategory>(json, JSONOptions);
            if (cached is null)
            {
                return (null, false);
            }

            cached.Items ??= new List<WikiItemSummary>();
            cached.Details = cached.Details is null
                ? new Dictionary<string, WikiItemDetail>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, WikiItemDetail>(cached.Details, StringComparer.OrdinalIgnoreCase);

            bool isFresh = (_clock() - cached.UpdatedAt) <= _TTL;
            return (cached, isFresh);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Gameta.CacheUnreadable ErrorType={0}", error.GetType().Name);
            return (null, false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task WriteAsync(GametaCachedCategory data, CancellationToken ct = default)
    {
        var gate = GetCategoryLock(data.Category);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            JSONStorage.Write(GetCategoryCachePath(data.Category), data, JSONOptions);
        }
        finally
        {
            gate.Release();
        }
    }
}
