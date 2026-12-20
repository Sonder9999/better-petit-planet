using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

/// <summary>
/// 从本地外部文件或配置字符串读取米哈游 Cookie，支持标准 Cookie 字符串与浏览器导出的 JSON 数组/对象。
/// </summary>
public sealed class FileMihoyoCookieProvider : IMihoyoCookieProvider
{
    private readonly MihoyoMarketOptions _options;

    public FileMihoyoCookieProvider(MihoyoMarketOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<MihoyoCookieLoadResult> GetCookieHeaderAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(_options.RawCookieHeader))
        {
            return ParseRawContent(_options.RawCookieHeader);
        }

        string path = _options.CookieFilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return new MihoyoCookieLoadResult(false, string.Empty, "未找到米哈游 Cookie 配置文件。");
        }

        string normalized = path.Replace('/', Path.DirectorySeparatorChar);
        string resolvedPath = Path.IsPathRooted(normalized)
            ? normalized
            : Path.Combine(AppPathResolver.InstallRoot, normalized);
        if (!File.Exists(resolvedPath))
        {
            return new MihoyoCookieLoadResult(false, string.Empty, "未找到米哈游 Cookie 配置文件。");
        }

        try
        {
            string content = await File.ReadAllTextAsync(resolvedPath, ct).ConfigureAwait(false);
            return ParseRawContent(content);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new MihoyoCookieLoadResult(false, string.Empty, $"读取 Cookie 文件失败: {ex.Message}");
        }
    }

    public static MihoyoCookieLoadResult ParseRawContent(string? rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return new MihoyoCookieLoadResult(false, string.Empty, "Cookie 内容为空。");
        }

        string trimmed = rawContent.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    return ParseCookieJsonArray(doc.RootElement);
                }

                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return ParseCookieJsonObject(doc.RootElement);
                }
            }
            catch (JsonException ex)
            {
                return new MihoyoCookieLoadResult(false, string.Empty, $"Cookie JSON 格式无效: {ex.Message}");
            }
        }

        return ParseCookieHeaderString(trimmed);
    }

    private static MihoyoCookieLoadResult ParseCookieJsonArray(JsonElement arrayElement)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in arrayElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (item.TryGetProperty("domain", out var domainProp) && domainProp.ValueKind == JsonValueKind.String)
            {
                string domain = domainProp.GetString() ?? string.Empty;
                if (!IsAllowedMihoyoDomain(domain))
                {
                    continue;
                }
            }

            string? name = TryGetString(item, "name");
            string? value = TryGetString(item, "value");
            if (!string.IsNullOrWhiteSpace(name) && value is not null)
            {
                pairs[name.Trim()] = value.Trim();
            }
        }

        if (pairs.Count == 0)
        {
            return new MihoyoCookieLoadResult(false, string.Empty, "Cookie JSON 中未包含有效的米哈游域 Cookie。");
        }

        string header = string.Join("; ", pairs.Select(kv => $"{kv.Key}={kv.Value}"));
        return new MihoyoCookieLoadResult(true, header);
    }

    private static MihoyoCookieLoadResult ParseCookieJsonObject(JsonElement objElement)
    {
        if (objElement.TryGetProperty("cookies", out var cookiesProp) && cookiesProp.ValueKind == JsonValueKind.Array)
        {
            return ParseCookieJsonArray(cookiesProp);
        }

        foreach (string key in new[] { "cookie_header", "cookieHeader", "cookie", "Cookie" })
        {
            string? raw = TryGetString(objElement, key);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return ParseCookieHeaderString(raw);
            }
        }

        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in objElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                string? val = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(prop.Name) && val is not null)
                {
                    pairs[prop.Name.Trim()] = val.Trim();
                }
            }
        }

        if (pairs.Count == 0)
        {
            return new MihoyoCookieLoadResult(false, string.Empty, "Cookie JSON 对象中未找到有效键值。");
        }

        string header = string.Join("; ", pairs.Select(kv => $"{kv.Key}={kv.Value}"));
        return new MihoyoCookieLoadResult(true, header);
    }

    private static MihoyoCookieLoadResult ParseCookieHeaderString(string rawHeader)
    {
        string normalized = rawHeader.Trim();
        if (normalized.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["Cookie:".Length..].Trim();
        }

        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] segments = normalized.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string segment in segments)
        {
            int eqIndex = segment.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            string name = segment[..eqIndex].Trim();
            string value = segment[(eqIndex + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                pairs[name] = value;
            }
        }

        if (pairs.Count == 0)
        {
            return new MihoyoCookieLoadResult(false, string.Empty, "Cookie 字符串格式无效。");
        }

        string header = string.Join("; ", pairs.Select(kv => $"{kv.Key}={kv.Value}"));
        return new MihoyoCookieLoadResult(true, header);
    }

    private static bool IsAllowedMihoyoDomain(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            return true;
        }

        string normalized = domain.Trim().TrimStart('.').ToLowerInvariant();
        return normalized == "mihoyo.com"
            || normalized.EndsWith(".mihoyo.com", StringComparison.Ordinal)
            || normalized == "hoyoverse.com"
            || normalized.EndsWith(".hoyoverse.com", StringComparison.Ordinal);
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }
}

public sealed class StaticMihoyoCookieProvider : IMihoyoCookieProvider
{
    private readonly string? _rawCookie;

    public StaticMihoyoCookieProvider(string? rawCookie)
    {
        _rawCookie = rawCookie;
    }

    public Task<MihoyoCookieLoadResult> GetCookieHeaderAsync(CancellationToken ct = default)
    {
        return Task.FromResult(FileMihoyoCookieProvider.ParseRawContent(_rawCookie));
    }
}
