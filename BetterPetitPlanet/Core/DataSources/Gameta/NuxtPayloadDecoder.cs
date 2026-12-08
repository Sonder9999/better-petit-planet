using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

/// <summary>
/// 独立解码 Nuxt 3 devalue 扁平引用数组格式（_payload.json 与 HTML 中的 __NUXT_DATA__）。
/// </summary>
public sealed class NuxtPayloadDecoder
{
    private static readonly Regex NuxtDataScriptRegex = new(
        @"<script\b[^>]*\bid\s*=\s*[""']__NUXT_DATA__[""'][^>]*>(?<json>.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// 解码 Nuxt 3 _payload.json 字符串为已展开的 JsonNode 树。
    /// </summary>
    public static JsonNode? Decode(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        return Decode(doc.RootElement);
    }

    /// <summary>
    /// 解码 JsonElement（扁平引用数组）为已展开的 JsonNode 树。
    /// </summary>
    public static JsonNode? Decode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            return JsonNode.Parse(root.GetRawText());
        }

        int count = root.GetArrayLength();
        if (count == 0)
        {
            return null;
        }

        var rawItems = new JsonElement[count];
        for (int i = 0; i < count; i++)
        {
            rawItems[i] = root[i];
        }

        var memo = new Dictionary<int, JsonNode?>();
        var visiting = new HashSet<int>();
        return ResolveIndex(0, rawItems, memo, visiting);
    }

    /// <summary>
    /// 从 Nuxt 3 SSR/SSG HTML 文档中提取并解码 __NUXT_DATA__ 脚本内容。
    /// </summary>
    public static JsonNode? ExtractNuxtDataFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        Match match = NuxtDataScriptRegex.Match(html);
        if (!match.Success)
        {
            return null;
        }

        string json = match.Groups["json"].Value.Trim();
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        return Decode(json);
    }

    private static JsonNode? ResolveIndex(
        int index,
        JsonElement[] rawItems,
        Dictionary<int, JsonNode?> memo,
        HashSet<int> visiting)
    {
        // devalue 负索引特殊常量：-1 undefined, -2 NaN, -3 Infinity, -4 -Infinity, -5 -0, -6 sparse hole
        if (index < 0)
        {
            return index == -5 ? JsonValue.Create(0) : null;
        }

        if (index >= rawItems.Length)
        {
            return null;
        }

        if (memo.TryGetValue(index, out var cached))
        {
            return cached?.DeepClone();
        }

        if (!visiting.Add(index))
        {
            return null;
        }

        JsonNode? resolved;
        try
        {
            resolved = ResolveElement(rawItems[index], rawItems, memo, visiting);
        }
        finally
        {
            visiting.Remove(index);
        }

        memo[index] = resolved;
        return resolved?.DeepClone();
    }

    private static JsonNode? ResolveElement(
        JsonElement element,
        JsonElement[] rawItems,
        Dictionary<int, JsonNode?> memo,
        HashSet<int> visiting)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => JsonValue.Create(true),
            JsonValueKind.False => JsonValue.Create(false),
            JsonValueKind.String => JsonValue.Create(element.GetString()),
            JsonValueKind.Number => ParseNumber(element),
            JsonValueKind.Object => ResolveObject(element, rawItems, memo, visiting),
            JsonValueKind.Array => ResolveArray(element, rawItems, memo, visiting),
            _ => null
        };
    }

    private static JsonNode? ResolveObject(
        JsonElement objElement,
        JsonElement[] rawItems,
        Dictionary<int, JsonNode?> memo,
        HashSet<int> visiting)
    {
        var result = new JsonObject();
        foreach (var prop in objElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int refIndex))
            {
                result[prop.Name] = ResolveIndex(refIndex, rawItems, memo, visiting);
            }
            else
            {
                result[prop.Name] = ResolveElement(prop.Value, rawItems, memo, visiting);
            }
        }

        return result;
    }

    private static JsonNode? ResolveArray(
        JsonElement arrElement,
        JsonElement[] rawItems,
        Dictionary<int, JsonNode?> memo,
        HashSet<int> visiting)
    {
        int length = arrElement.GetArrayLength();
        if (length == 0)
        {
            return new JsonArray();
        }

        // 检查 Nuxt 3 / devalue 类型标签数组，如 ["ShallowReactive", 2]、["Reactive", 2]、["Set", ...]、["Map", ...]
        JsonElement first = arrElement[0];
        if (first.ValueKind == JsonValueKind.String)
        {
            string? tag = first.GetString();
            if (TryResolveTaggedArray(tag, arrElement, rawItems, memo, visiting, out var taggedResult))
            {
                return taggedResult;
            }
        }

        var result = new JsonArray();
        for (int i = 0; i < length; i++)
        {
            JsonElement item = arrElement[i];
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int refIndex))
            {
                result.Add(ResolveIndex(refIndex, rawItems, memo, visiting));
            }
            else
            {
                result.Add(ResolveElement(item, rawItems, memo, visiting));
            }
        }

        return result;
    }

    private static bool TryResolveTaggedArray(
        string? tag,
        JsonElement arrElement,
        JsonElement[] rawItems,
        Dictionary<int, JsonNode?> memo,
        HashSet<int> visiting,
        out JsonNode? result)
    {
        int length = arrElement.GetArrayLength();
        switch (tag)
        {
            case "ShallowReactive":
            case "Reactive":
            case "Ref":
            case "ShallowRef":
            case "NuxtError":
            case "Object":
                if (length >= 2)
                {
                    result = ResolveRefOrLiteral(arrElement[1], rawItems, memo, visiting);
                    return true;
                }
                result = null;
                return true;

            case "EmptyRef":
            case "EmptyShallowRef":
                result = null;
                return true;

            case "Set":
            {
                var arr = new JsonArray();
                for (int i = 1; i < length; i++)
                {
                    arr.Add(ResolveRefOrLiteral(arrElement[i], rawItems, memo, visiting));
                }
                result = arr;
                return true;
            }

            case "Map":
            {
                var obj = new JsonObject();
                for (int i = 1; i + 1 < length; i += 2)
                {
                    JsonNode? keyNode = ResolveRefOrLiteral(arrElement[i], rawItems, memo, visiting);
                    JsonNode? valNode = ResolveRefOrLiteral(arrElement[i + 1], rawItems, memo, visiting);
                    string key = keyNode?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(key))
                    {
                        obj[key] = valNode;
                    }
                }
                result = obj;
                return true;
            }

            case "Date":
            case "BigInt":
            case "URL":
                result = length >= 2 ? ResolveRefOrLiteral(arrElement[1], rawItems, memo, visiting) : null;
                return true;

            case "RegExp":
                result = length >= 2 ? ResolveRefOrLiteral(arrElement[1], rawItems, memo, visiting) : null;
                return true;

            default:
                result = null;
                return false;
        }
    }

    private static JsonNode? ResolveRefOrLiteral(
        JsonElement element,
        JsonElement[] rawItems,
        Dictionary<int, JsonNode?> memo,
        HashSet<int> visiting)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int refIndex))
        {
            return ResolveIndex(refIndex, rawItems, memo, visiting);
        }

        return ResolveElement(element, rawItems, memo, visiting);
    }

    private static JsonNode ParseNumber(JsonElement element)
    {
        if (element.TryGetInt64(out long longVal))
        {
            return JsonValue.Create(longVal);
        }

        if (element.TryGetDouble(out double doubleVal))
        {
            return JsonValue.Create(doubleVal);
        }

        return JsonValue.Create(element.GetRawText());
    }
}
