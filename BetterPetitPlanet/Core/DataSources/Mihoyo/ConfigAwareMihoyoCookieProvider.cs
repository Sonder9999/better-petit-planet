using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

/// <summary>
/// 动态联动 AppConfig.Market 的米哈游 Cookie 读取器：
/// 优先读取 config.json 中配置的 CookieHeader / CookieFilePath，
/// 未配置时依次回退 config/act.mihoyo.com_cookies.json 与 MihoyoMarketOptions 默认路径。
/// </summary>
public sealed class ConfigAwareMihoyoCookieProvider : IMihoyoCookieProvider
{
    private readonly IConfigService _configService;
    private readonly MihoyoMarketOptions _options;

    public ConfigAwareMihoyoCookieProvider(
        IConfigService configService,
        MihoyoMarketOptions options)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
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
                "未找到米哈游 Cookie 配置文件（请在 config/act.mihoyo.com_cookies.json 或 config/mihoyo_cookies.json 中配置）。");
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

    private static string? ResolveExistingCookieFile(string? configuredPath, string? optionDefaultPath)
    {
        string[] candidates =
        {
            configuredPath ?? string.Empty,
            Path.Combine(AppContext.BaseDirectory, "config", "act.mihoyo.com_cookies.json"),
            optionDefaultPath ?? string.Empty,
            Path.Combine(AppContext.BaseDirectory, "config", "mihoyo_cookies.json")
        };

        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string fullPath = Path.IsPathRooted(candidate)
                ? candidate
                : Path.Combine(AppContext.BaseDirectory, candidate);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        return null;
    }
}
