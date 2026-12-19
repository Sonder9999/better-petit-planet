using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BetterPetitPlanet.Integrations.Gameta;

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
        if (count > 500_000)
            throw new JsonException("Wiki.InvalidPayload");
        if (count == 0)
        {
            return null;
        }

        var rawItems = new JsonElement[count];
        for (int i = 0; i < count; i++)
        {
            rawItems[i] = root[i];
        }

        return ResolveIndex(0, rawItems, new DecodeBudget());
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
        DecodeBudget budget)
    {
        budget.Visit();
        // devalue 负索引特殊常量：-1 undefined, -2 NaN, -3 Infinity, -4 -Infinity, -5 -0, -6 sparse hole
        if (index < 0)
        {
            return index == -5 ? JsonValue.Create(0) : null;
        }

        if (index >= rawItems.Length)
        {
            return null;
        }

        if (!budget.Visiting.Add(index))
        {
            return null;
        }

        try
        {
            return ResolveElement(rawItems[index], rawItems, budget);
        }
        finally
        {
            budget.Visiting.Remove(index);
        }
    }

    private static JsonNode? ResolveElement(
        JsonElement element,
        JsonElement[] rawItems,
        DecodeBudget budget)
    {
        budget.Enter();
        try
        {
            return element.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.True => JsonValue.Create(true),
                JsonValueKind.False => JsonValue.Create(false),
                JsonValueKind.String => budget.ReadString(element),
                JsonValueKind.Number => ParseNumber(element),
                JsonValueKind.Object => ResolveObject(element, rawItems, budget),
                JsonValueKind.Array => ResolveArray(element, rawItems, budget),
                _ => null
            };
        }
        finally
        {
            budget.Exit();
        }
    }

    private static JsonNode? ResolveObject(
        JsonElement objElement,
        JsonElement[] rawItems,
        DecodeBudget budget)
    {
        var result = new JsonObject();
        foreach (var prop in objElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int refIndex))
            {
                result[prop.Name] = ResolveIndex(refIndex, rawItems, budget);
            }
            else
            {
                result[prop.Name] = ResolveElement(prop.Value, rawItems, budget);
            }
        }

        return result;
    }

    private static JsonNode? ResolveArray(
        JsonElement arrElement,
        JsonElement[] rawItems,
        DecodeBudget budget)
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
            if (TryResolveTaggedArray(tag, arrElement, rawItems, budget, out var taggedResult))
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
                result.Add(ResolveIndex(refIndex, rawItems, budget));
            }
            else
            {
                result.Add(ResolveElement(item, rawItems, budget));
            }
        }

        return result;
    }

    private static bool TryResolveTaggedArray(
        string? tag,
        JsonElement arrElement,
        JsonElement[] rawItems,
        DecodeBudget budget,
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
                    result = ResolveRefOrLiteral(arrElement[1], rawItems, budget);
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
                    arr.Add(ResolveRefOrLiteral(arrElement[i], rawItems, budget));
                }
                result = arr;
                return true;
            }

            case "Map":
            {
                var obj = new JsonObject();
                for (int i = 1; i + 1 < length; i += 2)
                {
                    JsonNode? keyNode = ResolveRefOrLiteral(arrElement[i], rawItems, budget);
                    JsonNode? valNode = ResolveRefOrLiteral(arrElement[i + 1], rawItems, budget);
                    string key = keyNode is JsonValue ? keyNode.ToString() : string.Empty;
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
                result = length >= 2 ? ResolveRefOrLiteral(arrElement[1], rawItems, budget) : null;
                return true;

            case "RegExp":
                result = length >= 2 ? ResolveRefOrLiteral(arrElement[1], rawItems, budget) : null;
                return true;

            default:
                result = null;
                return false;
        }
    }

    private static JsonNode? ResolveRefOrLiteral(
        JsonElement element,
        JsonElement[] rawItems,
        DecodeBudget budget)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int refIndex))
        {
            return ResolveIndex(refIndex, rawItems, budget);
        }

        return ResolveElement(element, rawItems, budget);
    }

    private sealed class DecodeBudget
    {
        private const int MaxDepth = 128;
        private const int MaxSteps = 1_000_000;
        private const int MaxTextLength = 32 * 1024 * 1024;
        private int _depth;
        private int _steps;
        private int _characters;

        public HashSet<int> Visiting { get; } = [];

        public void Enter()
        {
            Visit();
            if (++_depth > MaxDepth)
                throw new JsonException("Wiki.InvalidPayload");
        }

        public void Visit()
        {
            if (++_steps > MaxSteps)
                throw new JsonException("Wiki.InvalidPayload");
        }

        public void Exit() => _depth--;

        public JsonNode? ReadString(JsonElement value)
        {
            string? text = value.GetString();
            _characters += text?.Length ?? 0;
            if (_characters > MaxTextLength)
                throw new JsonException("Wiki.InvalidPayload");
            return JsonValue.Create(text);
        }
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
