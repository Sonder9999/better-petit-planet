using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaWikiDataService
{
    private List<WikiItemSummary> ParseCategoryItemsFromPayload(WikiCategory category, string payloadJson)
    {
        try
        {
            var decoded = NuxtPayloadDecoder.Decode(payloadJson);
            return ParseCategoryItemsFromNode(category, decoded);
        }
        catch (JsonException)
        {
            return new List<WikiItemSummary>();
        }
    }

    private List<WikiItemSummary> ParseCategoryItemsFromNode(WikiCategory category, JsonNode? rootNode)
    {
        var results = new List<WikiItemSummary>();
        if (rootNode is not JsonObject rootObj)
        {
            return results;
        }

        JsonObject? dataObj = rootObj["data"] as JsonObject;
        if (dataObj is null)
        {
            return results;
        }

        var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in dataObj)
        {
            CollectSummariesFromNode(category, kv.Value, results, seenSlugs);
        }

        return results;
    }

    private void CollectSummariesFromNode(
        WikiCategory category,
        JsonNode? node,
        List<WikiItemSummary> results,
        HashSet<string> seenSlugs)
    {
        if (node is JsonArray array)
        {
            foreach (var elem in array)
            {
                if (elem is JsonObject obj && LooksLikeItemObject(obj))
                {
                    var summary = MapItemSummary(category, obj);
                    if (seenSlugs.Add(summary.Slug))
                    {
                        results.Add(summary);
                    }
                }
            }
        }
        else if (node is JsonObject obj)
        {
            if (LooksLikeItemObject(obj))
            {
                var summary = MapItemSummary(category, obj);
                if (seenSlugs.Add(summary.Slug))
                {
                    results.Add(summary);
                }
                return;
            }

            foreach (var prop in obj)
            {
                if (prop.Value is JsonArray or JsonObject)
                {
                    CollectSummariesFromNode(category, prop.Value, results, seenSlugs);
                }
            }
        }
    }

    private static bool LooksLikeItemObject(JsonObject obj)
    {
        bool hasSlug = !string.IsNullOrWhiteSpace(GetString(obj, "slug"));
        bool hasName = !string.IsNullOrWhiteSpace(GetString(obj, "name"));
        return hasSlug && hasName;
    }

    private JsonObject? ExtractPrimaryDetailObject(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        JsonNode? decoded;
        try
        {
            decoded = NuxtPayloadDecoder.Decode(payloadJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (decoded is not JsonObject rootObj || rootObj["data"] is not JsonObject dataObj)
        {
            return null;
        }

        foreach (var kv in dataObj)
        {
            if (kv.Value is JsonObject entryObj && entryObj.Count > 0)
            {
                return entryObj;
            }
        }

        return null;
    }

    private WikiItemSummary MapItemSummary(WikiCategory category, JsonObject obj, string? fallbackSlug = null)
    {
        string slug = FirstNonEmpty(GetString(obj, "slug"), fallbackSlug) ?? string.Empty;
        string id = FirstNonEmpty(GetScalarString(obj, "id"), slug) ?? string.Empty;
        string name = FirstNonEmpty(GetString(obj, "name"), slug) ?? string.Empty;

        string subCategory = FirstNonEmpty(
            GetString(obj, "groupName"),
            GetString(obj, "galaxy"),
            GetString(obj, "type"),
            GetString(obj, "category"),
            _messages?.GetCategoryDisplayName(category)) ?? string.Empty;

        string rarityOrTag = FirstNonEmpty(
            GetString(obj, "rarity"),
            GetString(obj, "kind"),
            GetNestedString(obj, "bday", "short"),
            GetString(obj, "cookware")) ?? string.Empty;

        string iconPath = FirstNonEmpty(
            GetString(obj, "pic"),
            GetString(obj, "head"),
            GetString(obj, "art"),
            GetString(obj, "icon")) ?? string.Empty;
        string iconURL = ResolveAssetURL(iconPath);

        int? sellPrice = GetNullableInt(obj, "sell")
            ?? GetNullableInt(obj, "price")
            ?? GetNestedNullableInt(obj, "facts", "sell");

        string shortNote = FirstNonEmpty(
            GetString(obj, "nick"),
            GetString(obj, "line"),
            GetString(obj, "planet"),
            GetString(obj, "desc")) ?? string.Empty;

        return new WikiItemSummary(
            Id: id,
            Slug: slug,
            Category: category,
            Name: name,
            SubCategory: subCategory,
            RarityOrTag: rarityOrTag,
            IconURL: iconURL,
            SellPrice: sellPrice,
            ShortNote: shortNote);
    }

    private WikiItemDetail MapItemDetail(WikiCategory category, string slug, JsonObject obj)
    {
        var summary = MapItemSummary(category, obj, slug);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var ingredientsOrSources = new List<string>();

        // 友邻特有字段
        AddIfPresent(attributes, "Wiki.Fact.Nickname", GetString(obj, "nick"));
        AddIfPresent(attributes, "Wiki.Fact.Galaxy", GetString(obj, "galaxy"));
        AddIfPresent(attributes, "Wiki.Fact.Planet", GetString(obj, "planet"));
        AddIfPresent(attributes, "Wiki.Fact.Birthday", GetNestedString(obj, "bday", "long") ?? GetNestedString(obj, "bday", "short"));
        AddIfPresent(attributes, "Wiki.Fact.Schedule", GetString(obj, "schedule"));
        AddJoinedNamesIfPresent(attributes, "Wiki.Fact.Traits", obj["traits"]);
        AddJoinedNamesIfPresent(attributes, "Wiki.Fact.Likes", obj["likes"]);
        AddJoinedNamesIfPresent(attributes, "Wiki.Fact.Dislikes", obj["dislikes"]);

        // 菜谱与其他条目特有字段
        AddIfPresent(attributes, "Wiki.Fact.Group", GetString(obj, "groupName"));
        AddIfPresent(attributes, "Wiki.Fact.Type", GetString(obj, "type"));
        AddIfPresent(attributes, "Wiki.Fact.Cookware", GetString(obj, "cookware"));
        if (obj["facts"] is JsonObject facts)
        {
            AddIfPresent(attributes, "Wiki.Fact.Taste", GetString(facts, "taste"));
            AddIfPresent(attributes, "Wiki.Fact.Seconds", GetScalarString(facts, "seconds"));
            AddIfPresent(attributes, "Wiki.Fact.Energy", GetScalarString(facts, "energy"));
            AddIfPresent(attributes, "Wiki.Fact.Sell", GetScalarString(facts, "sell"));
            AddIfPresent(attributes, "Wiki.Fact.Chef", GetScalarString(facts, "chef"));
        }

        // 通用字段补充
        AddIfPresent(attributes, "Wiki.Fact.Rarity", GetString(obj, "rarity"));
        AddIfPresent(attributes, "Wiki.Fact.Location", GetString(obj, "location"));
        AddIfPresent(attributes, "Wiki.Fact.Time", GetString(obj, "time"));
        AddIfPresent(attributes, "Wiki.Fact.Weather", GetString(obj, "weather"));

        // 原料 / 最爱礼物 / 获取方式
        if (obj["ings"] is JsonArray ings)
        {
            foreach (var node in ings)
            {
                if (node is JsonObject ingObj)
                {
                    string? ingName = GetString(ingObj, "name");
                    int? qty = GetNullableInt(ingObj, "n");
                    if (!string.IsNullOrWhiteSpace(ingName))
                    {
                        ingredientsOrSources.Add(qty.HasValue && qty.Value > 0 ? $"{ingName} x{qty.Value}" : ingName);
                    }
                }
            }
        }

        if (obj["loves"] is JsonArray loves)
        {
            foreach (var node in loves)
            {
                if (node is JsonObject loveObj)
                {
                    string? loveName = GetString(loveObj, "name");
                    if (!string.IsNullOrWhiteSpace(loveName))
                    {
                        ingredientsOrSources.Add(loveName);
                    }
                }
            }
        }

        if (obj["ways"] is JsonArray ways)
        {
            foreach (var node in ways)
            {
                if (node is JsonObject wayObj)
                {
                    string? head = GetString(wayObj, "head");
                    if (!string.IsNullOrWhiteSpace(head))
                    {
                        ingredientsOrSources.Add(head);
                    }
                }
            }
        }

        string description = FirstNonEmpty(
            GetString(obj, "lead"),
            GetString(obj, "desc"),
            GetString(obj, "line")) ?? string.Empty;

        return new WikiItemDetail(
            Summary: summary,
            Attributes: attributes,
            IngredientsOrSources: ingredientsOrSources,
            Description: description);
    }

    private static string? GetString(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue val && val.TryGetValue<string>(out string? str))
        {
            return str;
        }

        return null;
    }

    private static string? GetScalarString(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue<string>(out string? str))
        {
            return str;
        }

        if (val.TryGetValue<long>(out long longVal))
        {
            return longVal.ToString(CultureInfo.InvariantCulture);
        }

        if (val.TryGetValue<double>(out double dblVal))
        {
            return dblVal.ToString(CultureInfo.InvariantCulture);
        }

        if (val.TryGetValue<bool>(out bool boolVal))
        {
            return boolVal ? "true" : "false";
        }

        return null;
    }

    private static string? GetNestedString(JsonObject obj, string parentKey, string childKey)
    {
        return obj[parentKey] is JsonObject child ? GetString(child, childKey) : null;
    }

    private static int? GetNullableInt(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue<int>(out int intVal))
        {
            return intVal;
        }

        if (val.TryGetValue<long>(out long longVal) && longVal is >= int.MinValue and <= int.MaxValue)
        {
            return (int)longVal;
        }

        if (val.TryGetValue<string>(out string? str) && int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int? GetNestedNullableInt(JsonObject obj, string parentKey, string childKey)
    {
        return obj[parentKey] is JsonObject child ? GetNullableInt(child, childKey) : null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static void AddIfPresent(Dictionary<string, string> dict, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            dict[label] = value.Trim();
        }
    }

    private static void AddJoinedNamesIfPresent(Dictionary<string, string> dict, string label, JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count == 0)
        {
            return;
        }

        var names = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonObject obj)
            {
                string? name = GetString(obj, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name.Trim());
                }
            }
            else if (item is JsonValue val && val.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text))
            {
                names.Add(text.Trim());
            }
        }

        if (names.Count > 0)
        {
            dict[label] = string.Join("、", names);
        }
    }
}
