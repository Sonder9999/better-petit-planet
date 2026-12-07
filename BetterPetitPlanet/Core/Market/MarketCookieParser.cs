using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterPetitPlanet.Core.Market;

public sealed class CookieParseResult
{
    public bool IsValid { get; init; }
    public string CookieHeader { get; init; } = string.Empty;
    public int CookieCount { get; init; }
    public bool HasAuthToken { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// 解析浏览器原始 Cookie 字符串或扩展导出的 Cookie JSON（如 Cookie-Editor / EditThisCookie）。
/// </summary>
public static class MarketCookieParser
{
    private static readonly string[] AuthCookieNames =
    [
        "e_hyg_token",
        "cookie_token_v2",
        "cookie_token",
        "ltoken_v2",
        "ltoken"
    ];

    public static CookieParseResult ParseFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new CookieParseResult { IsValid = false, ErrorMessage = "Cookie 文件路径为空" };
        }

        if (!File.Exists(filePath))
        {
            return new CookieParseResult { IsValid = false, ErrorMessage = $"找不到 Cookie 文件: {filePath}" };
        }

        try
        {
            string content = File.ReadAllText(filePath);
            return Parse(content);
        }
        catch (Exception ex)
        {
            return new CookieParseResult { IsValid = false, ErrorMessage = $"读取 Cookie 文件失败: {ex.Message}" };
        }
    }

    public static CookieParseResult Parse(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return new CookieParseResult { IsValid = false, ErrorMessage = "Cookie 内容为空" };
        }

        string trimmed = rawInput.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            return ParseJsonCookies(trimmed);
        }

        return ParseRawCookieHeader(trimmed);
    }

    private static CookieParseResult ParseJsonCookies(string json)
    {
        try
        {
            var token = JToken.Parse(json);
            JArray array;
            if (token is JArray arr)
            {
                array = arr;
            }
            else if (token is JObject obj && obj["cookies"] is JArray nestedArr)
            {
                array = nestedArr;
            }
            else
            {
                return new CookieParseResult { IsValid = false, ErrorMessage = "JSON Cookie 格式不受支持，应为 Cookie 对象数组" };
            }

            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in array.OfType<JObject>())
            {
                string? domain = item["domain"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(domain) &&
                    !domain.Contains("mihoyo.com", StringComparison.OrdinalIgnoreCase) &&
                    !domain.Contains("hoyolab.com", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? name = item["name"]?.Value<string>()?.Trim();
                string? value = item["value"]?.Value<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(name) || value == null)
                {
                    continue;
                }

                pairs[name] = value;
            }

            return BuildResult(pairs);
        }
        catch (JsonException ex)
        {
            return new CookieParseResult { IsValid = false, ErrorMessage = $"JSON Cookie 解析失败: {ex.Message}" };
        }
    }

    private static CookieParseResult ParseRawCookieHeader(string header)
    {
        string cleaned = header;
        if (cleaned.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned["Cookie:".Length..].Trim();
        }

        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in cleaned.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;

            string name = part[..eq].Trim();
            string value = part[(eq + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                pairs[name] = value;
            }
        }

        return BuildResult(pairs);
    }

    private static CookieParseResult BuildResult(Dictionary<string, string> pairs)
    {
        if (pairs.Count == 0)
        {
            return new CookieParseResult
            {
                IsValid = false,
                ErrorMessage = "未解析到有效的米哈游 Cookie 字段"
            };
        }

        bool hasAuth = AuthCookieNames.Any(k => pairs.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v));
        string header = string.Join("; ", pairs.Select(kv => $"{kv.Key}={kv.Value}"));

        return new CookieParseResult
        {
            IsValid = true,
            CookieHeader = header,
            CookieCount = pairs.Count,
            HasAuthToken = hasAuth,
            ErrorMessage = hasAuth ? null : "未检测到登录凭证（如 e_hyg_token / cookie_token_v2），接口可能提示未登录"
        };
    }
}
