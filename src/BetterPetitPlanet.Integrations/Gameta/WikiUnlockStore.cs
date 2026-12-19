using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed record SettledNeighborInfo(string Slug, string Name, string? Nickname = null, string? ArtURL = null);

/// <summary>
/// 百科图鉴本地「已解锁」状态持久化存储（独立于远端缓存，刷新百科数据不丢失用户进度）。
/// </summary>
public sealed class WikiUnlockStore
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly UnlockPayload _data;

    public event Action<string, string, bool>? UnlockChanged;

    public WikiUnlockStore(AppPathResolver paths)
    {
        _filePath = paths.StatePath("wiki_unlocks.json");
        var stored = JSONStorage.Read<UnlockPayload>(_filePath)
            ?? JSONStorage.Read<UnlockPayload>(paths.DataPath("wiki_unlocks.json"));
        _data = new UnlockPayload
        {
            Recipes = new(stored?.Recipes ?? [], StringComparer.OrdinalIgnoreCase),
            Islets = new(stored?.Islets ?? [], StringComparer.OrdinalIgnoreCase),
            NeighborProfiles = new(stored?.NeighborProfiles ?? [], StringComparer.OrdinalIgnoreCase),
            Neighbors = new(stored?.Neighbors ?? [], StringComparer.OrdinalIgnoreCase),
            CollectedItems = new(stored?.CollectedItems ?? [], StringComparer.OrdinalIgnoreCase)
        };
    }

    public bool IsRecipeUnlocked(string? slug) => Contains("recipe", slug);
    public void SetRecipeUnlocked(string? slug, bool unlocked) => Set("recipe", slug, unlocked);
    public int UnlockedRecipeCount => Count("recipe");

    public bool IsIsletUnlocked(string? slug) => Contains("islet", slug);
    public void SetIsletUnlocked(string? slug, bool unlocked) => Set("islet", slug, unlocked);
    public int UnlockedIsletCount => Count("islet");

    public bool IsNeighborUnlocked(string? slug) => Contains("neighbor", slug);
    public void SetNeighborUnlocked(string? slug, bool unlocked) => SetNeighborSettled(slug, unlocked);
    public bool IsNeighborSettled(string? slug) => IsNeighborUnlocked(slug);
    public int SettledNeighborCount => Count("neighbor");

    public IReadOnlyList<SettledNeighborInfo> GetSettledNeighborsSnapshot()
    {
        lock (_lock)
            return _data.Neighbors.Select(key => _data.NeighborProfiles.GetValueOrDefault(key) ?? new(key, key))
                .OrderBy(profile => profile.Name, StringComparer.CurrentCulture).ToArray();
    }

    public void SetNeighborSettled(string? slug, bool settled, string? name = null, string? nickname = null, string? artURL = null)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;
        string key = slug.Trim();
        lock (_lock)
        {
            var previous = _data.NeighborProfiles.GetValueOrDefault(key);
            var profile = !settled ? null : string.IsNullOrWhiteSpace(name)
                ? previous ?? new(key, key) : new SettledNeighborInfo(key, name.Trim(), nickname, artURL);
            bool changed = settled ? _data.Neighbors.Add(key) : _data.Neighbors.Remove(key);
            if (!changed && previous == profile) return;

            void ApplyProfile(SettledNeighborInfo? value)
            {
                if (value is null) _data.NeighborProfiles.Remove(key);
                else _data.NeighborProfiles[key] = value;
            }

            ApplyProfile(profile);
            try { JSONStorage.Write(_filePath, _data); }
            catch
            {
                ApplyProfile(previous);
                if (changed)
                {
                    if (settled) _data.Neighbors.Remove(key);
                    else _data.Neighbors.Add(key);
                }
                throw;
            }
        }
        UnlockChanged?.Invoke("neighbor", key, settled);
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
        var keys = names.ToArray();
        var changedKeys = new List<string>();
        lock (_lock)
        {
            var set = _data.CollectedItems;
            foreach (var raw in keys)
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
                try { JSONStorage.Write(_filePath, _data); }
                catch
                {
                    foreach (string changedKey in changedKeys)
                        if (collected) set.Remove(changedKey);
                        else set.Add(changedKey);
                    throw;
                }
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
                try { JSONStorage.Write(_filePath, _data); }
                catch
                {
                    if (unlocked) set.Remove(key);
                    else set.Add(key);
                    throw;
                }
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

    private sealed class UnlockPayload
    {
        public HashSet<string> Recipes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Islets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, SettledNeighborInfo> NeighborProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Neighbors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CollectedItems { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
