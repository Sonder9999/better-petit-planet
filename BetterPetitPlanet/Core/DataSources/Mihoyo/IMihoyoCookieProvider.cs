using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

public sealed record MihoyoCookieLoadResult(
    bool HasCookie,
    string CookieHeader,
    string? ErrorMessage = null);

public interface IMihoyoCookieProvider
{
    Task<MihoyoCookieLoadResult> GetCookieHeaderAsync(CancellationToken ct = default);
}

public interface IMihoyoCookieStore
{
    /// <summary>默认相对路径（相对于程序根目录，例如 data/mihoyo_cookies.json）。</summary>
    string DefaultRelativeCookiePath { get; }

    /// <summary>解析出实际写入的本地 Cookie 文件路径。</summary>
    string ResolveCookieSavePath();

    /// <summary>将扫码登录获取的 Cookie 持久化到 data 目录并更新相对路径配置。</summary>
    Task<string> SaveCookiesAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken ct = default);
}
