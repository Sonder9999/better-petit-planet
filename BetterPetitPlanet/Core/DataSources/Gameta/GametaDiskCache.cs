using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.Config;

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
    private readonly ConcurrentDictionary<WikiCategory, SemaphoreSlim> _categoryLocks = new();

    private SemaphoreSlim GetCategoryLock(WikiCategory category) =>
        _categoryLocks.GetOrAdd(category, static _ => new SemaphoreSlim(1, 1));

    public GametaDiskCache(string cacheDirectory, TimeSpan ttl, Func<DateTimeOffset>? clock = null)
    {
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? Path.Combine(AppPathResolver.InstallRoot, "data", "cache", "gameta")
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
        finally
        {
            gate.Release();
        }
    }

    public async Task WriteAsync(GametaCachedCategory data, CancellationToken ct = default)
    {
        var gate = GetCategoryLock(data.Category);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            string path = GetCategoryCachePath(data.Category);
            string tempFile = $"{path}.{Guid.NewGuid():N}.tmp";
            tempPath = tempFile;

            string json = JsonSerializer.Serialize(data, JsonOptions);
            await File.WriteAllTextAsync(tempFile, json, ct).ConfigureAwait(false);

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Move(tempFile, path, overwrite: true);
                    tempPath = null;
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4)
                {
                    await Task.Delay(20 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }

            await File.WriteAllTextAsync(path, json, ct).ConfigureAwait(false);
        }
        finally
        {
            if (tempPath is not null && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            gate.Release();
        }
    }
}
