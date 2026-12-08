using System;
using System.Collections.Generic;
using System.Text.Json;
using BetterPetitPlanet.Core.DataSources.Contracts;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

/// <summary>
/// 解析并索引 gameta.gg 的 _i18n/.../zh-hans/messages.json 字典。
/// </summary>
public sealed class GametaI18nCatalog
{
    private readonly Dictionary<string, string> _entries;

    private GametaI18nCatalog(Dictionary<string, string> entries)
    {
        _entries = entries;
    }

    public static GametaI18nCatalog Empty { get; } = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public int Count => _entries.Count;

    public static GametaI18nCatalog Parse(string json, string locale = "zh-hans")
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Empty;
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return Empty;
        }

        JsonElement scope = doc.RootElement;
        if (!string.IsNullOrWhiteSpace(locale)
            && doc.RootElement.TryGetProperty(locale, out var localeObj)
            && localeObj.ValueKind == JsonValueKind.Object)
        {
            scope = localeObj;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Flatten(scope, prefix: string.Empty, map);
        return new GametaI18nCatalog(map);
    }

    public bool TryGet(string key, out string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            value = string.Empty;
            return false;
        }

        return _entries.TryGetValue(key, out value!);
    }

    public string GetOrDefault(string key, string fallback)
    {
        return TryGet(key, out string value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : fallback;
    }

    public string GetCategoryDisplayName(WikiCategory category)
    {
        return category switch
        {
            WikiCategory.Recipes => GetOrDefault("nav.recipes", GetOrDefault("foot.recipes", "菜谱")),
            WikiCategory.Fish => GetOrDefault("foot.fish", "鱼类"),
            WikiCategory.Crops => GetOrDefault("foot.crops", "作物"),
            WikiCategory.Flowers => GetOrDefault("foot.flowers", "鲜花"),
            WikiCategory.Bugs => GetOrDefault("foot.bugs", "虫类"),
            WikiCategory.ShoreCreatures => GetOrDefault("foot.shore", "海滨生物"),
            WikiCategory.Neighbors => GetOrDefault("nav.neighbors", GetOrDefault("foot.neighbors", "友邻")),
            WikiCategory.Materials => GetOrDefault("foot.materials", "材料"),
            _ => category.ToString()
        };
    }

    private static void Flatten(JsonElement element, string prefix, Dictionary<string, string> target)
    {
        foreach (var prop in element.EnumerateObject())
        {
            string fullKey = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                Flatten(prop.Value, fullKey, target);
            }
            else if (prop.Value.ValueKind == JsonValueKind.String)
            {
                target[fullKey] = prop.Value.GetString() ?? string.Empty;
            }
        }
    }
}
