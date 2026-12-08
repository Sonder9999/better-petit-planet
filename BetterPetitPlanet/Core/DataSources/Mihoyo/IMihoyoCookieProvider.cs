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
