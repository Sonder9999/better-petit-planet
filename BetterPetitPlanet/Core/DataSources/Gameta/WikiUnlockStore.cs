using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

public sealed record SettledNeighborInfo(
    string Slug,
    string Name,
    string Nickname = "",
    string ArtUrl = "");

/// <summary>
/// 百科图鉴本地「已解锁 / 已入驻」状态持久化存储（独立于远端缓存，刷新百科数据不丢失用户进度）。
/// </summary>
public sealed class WikiUnlockStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly object _lock = new();
    private UnlockPayload _data;

    public event Action<string, string, bool>? UnlockChanged;

    public WikiUnlockStore()
        : this(Path.Combine(AppPathResolver.InstallRoot, "data", "wiki_unlocks.json"))
    {
    }

    public WikiUnlockStore(string filePath)
    {
        _filePath = filePath;
        _data = LoadFromDisk();
    }

    public bool IsRecipeUnlocked(string? slug) => Contains("recipe", slug);
    public void SetRecipeUnlocked(string? slug, bool unlocked) => Set("recipe", slug, unlocked);
    public int UnlockedRecipeCount => Count("recipe");

    public bool IsIsletUnlocked(string? slug) => Contains("islet", slug);
    public void SetIsletUnlocked(string? slug, bool unlocked) => Set("islet", slug, unlocked);
    public int UnlockedIsletCount => Count("islet");

    public bool IsNeighborUnlocked(string? slug) => Contains("neighbor", slug);
    public void SetNeighborUnlocked(string? slug, bool unlocked) => Set("neighbor", slug, unlocked);

    public bool IsNeighborSettled(string? slug) => Contains("neighbor", slug);
    public int SettledNeighborCount => Count("neighbor");

    public void SetNeighborSettled(
        string? slug,
        bool settled,
        string? name = null,
        string? nickname = null,
        string? artUrl = null)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;
        string key = slug.Trim();
        bool statusChanged;
        bool profileChanged = false;

        lock (_lock)
        {
            var set = _data.Neighbors;
            statusChanged = settled ? set.Add(key) : set.Remove(key);

            if (settled)
            {
                string displayName = string.IsNullOrWhiteSpace(name)
                    ? (_data.NeighborProfiles.TryGetValue(key, out var existing) && !string.IsNullOrWhiteSpace(existing.Name) ? existing.Name : key)
                    : name.Trim();
                string nextNickname = nickname is not null
                    ? nickname.Trim()
                    : (_data.NeighborProfiles.TryGetValue(key, out var existingNick) ? existingNick.Nickname : string.Empty);
                string nextArtUrl = artUrl is not null
                    ? artUrl.Trim()
                    : (_data.NeighborProfiles.TryGetValue(key, out var existingArt) ? existingArt.ArtUrl : string.Empty);

                var nextProfile = new SettledNeighborInfo(key, displayName, nextNickname, nextArtUrl);
                if (!_data.NeighborProfiles.TryGetValue(key, out var prev) || prev != nextProfile)
                {
                    _data.NeighborProfiles[key] = nextProfile;
                    profileChanged = true;
                }
            }
            else if (_data.NeighborProfiles.Remove(key))
            {
                profileChanged = true;
            }

            if (statusChanged || profileChanged)
            {
                SaveToDisk();
            }
        }

        if (statusChanged)
        {
            UnlockChanged?.Invoke("neighbor", key, settled);
        }
    }

    public void UpdateSettledNeighborProfile(string? slug, string? name, string? nickname = null, string? artUrl = null)
    {
        if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(name)) return;
        string key = slug.Trim();
        lock (_lock)
        {
            if (!_data.Neighbors.Contains(key)) return;
            var next = new SettledNeighborInfo(
                key,
                name.Trim(),
                nickname?.Trim() ?? string.Empty,
                artUrl?.Trim() ?? string.Empty);
            if (_data.NeighborProfiles.TryGetValue(key, out var prev) && prev == next) return;
            _data.NeighborProfiles[key] = next;
            SaveToDisk();
        }
    }

    public IReadOnlyList<SettledNeighborInfo> GetSettledNeighborsSnapshot()
    {
        lock (_lock)
        {
            var list = new List<SettledNeighborInfo>(_data.Neighbors.Count);
            foreach (var slug in _data.Neighbors)
            {
                if (_data.NeighborProfiles.TryGetValue(slug, out var profile) && !string.IsNullOrWhiteSpace(profile.Name))
                {
                    list.Add(profile with { Slug = slug });
                }
                else
                {
                    list.Add(new SettledNeighborInfo(slug, slug));
                }
            }

            return list
                .OrderBy(n => n.Name, StringComparer.CurrentCulture)
                .ThenBy(n => n.Slug, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public bool IsItemCollected(string? name) => Contains("item", name);
    public void SetItemCollected(string? name, bool collected) => Set("item", name, collected);
    public int CollectedItemCount => Count("item");

    public IReadOnlyCollection<string> GetCollectedItemsSnapshot()
    {
        lock (_lock)
        {
            return new HashSet<string>(_data.CollectedItems, StringComparer.OrdinalIgnoreCase);
        }
    }

    public int SetItemsCollected(IEnumerable<string> names, bool collected)
    {
        var changedKeys = new List<string>();
        lock (_lock)
        {
            var set = _data.CollectedItems;
            foreach (var raw in names)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string key = raw.Trim();
                bool changed = collected ? set.Add(key) : set.Remove(key);
                if (changed)
                {
                    changedKeys.Add(key);
                }
            }

            if (changedKeys.Count > 0)
            {
                SaveToDisk();
            }
        }

        foreach (var key in changedKeys)
        {
            UnlockChanged?.Invoke("item", key, collected);
        }

        return changedKeys.Count;
    }

    private bool Contains(string kind, string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return false;
        lock (_lock)
        {
            return GetSet(kind).Contains(slug.Trim());
        }
    }

    private int Count(string kind)
    {
        lock (_lock)
        {
            return GetSet(kind).Count;
        }
    }

    private void Set(string kind, string? slug, bool unlocked)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;
        string key = slug.Trim();
        bool changed;
        lock (_lock)
        {
            var set = GetSet(kind);
            changed = unlocked ? set.Add(key) : set.Remove(key);
            if (changed)
            {
                SaveToDisk();
            }
        }

        if (changed)
        {
            UnlockChanged?.Invoke(kind, key, unlocked);
        }
    }

    private HashSet<string> GetSet(string kind) => kind switch
    {
        "recipe" => _data.Recipes,
        "islet" => _data.Islets,
        "neighbor" => _data.Neighbors,
        "item" => _data.CollectedItems,
        _ => _data.Recipes
    };

    private UnlockPayload LoadFromDisk()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                string json = File.ReadAllText(_filePath);
                var parsed = JsonSerializer.Deserialize<UnlockPayload>(json, JsonOptions);
                if (parsed is not null)
                {
                    return new UnlockPayload
                    {
                        Recipes = new HashSet<string>(parsed.Recipes ?? [], StringComparer.OrdinalIgnoreCase),
                        Islets = new HashSet<string>(parsed.Islets ?? [], StringComparer.OrdinalIgnoreCase),
                        Neighbors = new HashSet<string>(parsed.Neighbors ?? [], StringComparer.OrdinalIgnoreCase),
                        NeighborProfiles = parsed.NeighborProfiles is null
                            ? new Dictionary<string, SettledNeighborInfo>(StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, SettledNeighborInfo>(parsed.NeighborProfiles, StringComparer.OrdinalIgnoreCase),
                        CollectedItems = new HashSet<string>(parsed.CollectedItems ?? [], StringComparer.OrdinalIgnoreCase)
                    };
                }
            }
        }
        catch
        {
            // 文件损坏时回退为空集合
        }

        return new UnlockPayload();
    }

    private void SaveToDisk()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(_data, JsonOptions);
            File.WriteAllText(_filePath, json);
        }
        catch
        {
            // 忽略磁盘写入异常
        }
    }

    private sealed class UnlockPayload
    {
        public HashSet<string> Recipes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Islets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Neighbors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, SettledNeighborInfo> NeighborProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CollectedItems { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
