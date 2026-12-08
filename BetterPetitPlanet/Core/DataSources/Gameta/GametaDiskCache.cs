using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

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
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _cacheDirectory;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTimeOffset> _clock;

    public GametaDiskCache(string cacheDirectory, TimeSpan ttl, Func<DateTimeOffset>? clock = null)
    {
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "data", "cache", "gameta")
            : cacheDirectory;
        _ttl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromHours(24);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public string GetCategoryCachePath(WikiCategory category)
    {
        string fileName = $"{GetCategorySlug(category)}.json";
        return Path.Combine(_cacheDirectory, fileName);
    }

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
        string path = GetCategoryCachePath(category);
        if (!File.Exists(path))
        {
            return (null, false);
        }

        try
        {
            string json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            var cached = JsonSerializer.Deserialize<GametaCachedCategory>(json, JsonOptions);
            if (cached is null)
            {
                return (null, false);
            }

            cached.Items ??= new List<WikiItemSummary>();
            cached.Details = cached.Details is null
                ? new Dictionary<string, WikiItemDetail>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, WikiItemDetail>(cached.Details, StringComparer.OrdinalIgnoreCase);

            bool isFresh = (_clock() - cached.UpdatedAt) <= _ttl;
            return (cached, isFresh);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (null, false);
        }
    }

    public async Task WriteAsync(GametaCachedCategory data, CancellationToken ct = default)
    {
        Directory.CreateDirectory(_cacheDirectory);
        string path = GetCategoryCachePath(data.Category);
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";

        string json = JsonSerializer.Serialize(data, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
        File.Move(tempPath, path, overwrite: true);
    }
}
