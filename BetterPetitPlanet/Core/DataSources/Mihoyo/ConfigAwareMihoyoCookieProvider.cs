using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

/// <summary>
/// 动态联动 AppConfig.Market 的米哈游 Cookie 读写器：
/// 优先读取 config.json 中配置的 CookieHeader / CookieFilePath，
/// 未配置时依次回退 data/mihoyo_cookies.json、data/act.mihoyo.com_cookies.json 与旧版 config 目录路径。
/// 扫码登录成功后统一写入相对路径 data/mihoyo_cookies.json。
/// </summary>
public sealed class ConfigAwareMihoyoCookieProvider : IMihoyoCookieProvider, IMihoyoCookieStore
{
    public const string DefaultCookieRelativePath = "data/mihoyo_cookies.json";

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IConfigService _configService;
    private readonly MihoyoMarketOptions _options;

    public ConfigAwareMihoyoCookieProvider(
        IConfigService configService,
        MihoyoMarketOptions options)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public string DefaultRelativeCookiePath => DefaultCookieRelativePath;

    public string ResolveCookieSavePath()
    {
        string relative = DefaultCookieRelativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(AppPathResolver.InstallRoot, relative);
    }

    public async Task<MihoyoCookieLoadResult> GetCookieHeaderAsync(CancellationToken ct = default)
    {
        var market = _configService.Config.Market;

        if (!string.IsNullOrWhiteSpace(market.CookieHeader))
        {
            return FileMihoyoCookieProvider.ParseRawContent(market.CookieHeader);
        }

        if (!string.IsNullOrWhiteSpace(_options.RawCookieHeader))
        {
            return FileMihoyoCookieProvider.ParseRawContent(_options.RawCookieHeader);
        }

        string? resolvedPath = ResolveExistingCookieFile(market.CookieFilePath, _options.CookieFilePath);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return new MihoyoCookieLoadResult(
                false,
                string.Empty,
                "未找到米哈游 Cookie（请点击「刷新登录态」扫码登录，Cookie 将自动保存在 data/mihoyo_cookies.json）。");
        }

        try
        {
            string content = await File.ReadAllTextAsync(resolvedPath, ct).ConfigureAwait(false);
            return FileMihoyoCookieProvider.ParseRawContent(content);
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

    public async Task<string> SaveCookiesAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        if (cookies.Count == 0)
        {
            throw new InvalidOperationException("未获取到可保存的米哈游 Cookie。");
        }

        string targetPath = ResolveCookieSavePath();
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var entries = cookies
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new
            {
                domain = ".mihoyo.com",
                path = "/",
                name = kv.Key.Trim(),
                value = kv.Value.Trim()
            })
            .ToList();

        if (entries.Count == 0)
        {
            throw new InvalidOperationException("未获取到有效的米哈游 Cookie 字段。");
        }

        string json = JsonSerializer.Serialize(entries, WriteJsonOptions);
        string tempPath = targetPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct)
            .ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);

        // 仅保存相对路径到 config.json，避免硬编码绝对路径；并清理旧的內联过期 CookieHeader
        _configService.Config.Market.CookieHeader = string.Empty;
        _configService.Config.Market.CookieFilePath = DefaultCookieRelativePath;
        await _configService.SaveAsync().ConfigureAwait(false);

        return targetPath;
    }

    private static string? ResolveExistingCookieFile(string? configuredPath, string? optionDefaultPath)
    {
        string[] candidates =
        {
            configuredPath ?? string.Empty,
            DefaultCookieRelativePath,
            Path.Combine("data", "act.mihoyo.com_cookies.json"),
            optionDefaultPath ?? string.Empty,
            Path.Combine("config", "act.mihoyo.com_cookies.json"),
            Path.Combine("config", "mihoyo_cookies.json")
        };

        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string normalized = candidate.Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.IsPathRooted(normalized)
                ? normalized
                : Path.Combine(AppPathResolver.InstallRoot, normalized);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        return null;
    }
}
