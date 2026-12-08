using System;
using Microsoft.Web.WebView2.Core;

namespace BetterPetitPlanet.Core.PetitMaker;

public enum PetitMakerHostLaunchMode
{
    /// <summary>Serves local built static files from <c>data/petitmaker-dist/</c> via WebView2 virtual host mapping.</summary>
    OfflineVirtualHost = 0,

    /// <summary>Connects to a local Vite dev server (e.g. <c>http://localhost:5173</c> via <c>npm run dev:lite</c>).</summary>
    DevServer = 1,

    /// <summary>Neither local dist nor dev server is configured/available.</summary>
    Unavailable = 2,
}

public sealed record PetitMakerLaunchTarget(
    PetitMakerHostLaunchMode Mode,
    Uri? EntryUri,
    string? DistDirectory,
    string? AssetsDirectory,
    bool HasAssetsDirectory,
    string StatusHint);

/// <summary>
/// Resolves WebView2 virtual host names, launch URIs, dev-server fallback, and runtime checks.
/// </summary>
public static class PetitMakerHostConfiguration
{
    public const string AppVirtualHostName = "petitmaker.local";
    public const string AssetsVirtualHostName = "petitmaker-assets.local";
    public const string DevUrlEnvVar = "BPP_PETITMAKER_DEV_URL";
    public const string DefaultDevServerUrl = "http://localhost:5173";

    public static string AssetsBaseUrl => $"https://{AssetsVirtualHostName}/";

    public static PetitMakerLaunchTarget ResolveLaunchTarget(
        IPetitMakerAssetResolver assetResolver,
        bool preferDevServer = false,
        Func<string, string?>? envLookup = null)
    {
        ArgumentNullException.ThrowIfNull(assetResolver);
        envLookup ??= Environment.GetEnvironmentVariable;

        var inspection = assetResolver.Inspect();
        bool hasAssets = inspection.AssetsAvailability != PetitMakerAssetAvailability.Missing;

        string? envDevUrl = envLookup(DevUrlEnvVar);
        if (!string.IsNullOrWhiteSpace(envDevUrl) && Uri.TryCreate(envDevUrl.Trim(), UriKind.Absolute, out var customDevUri))
        {
            return new PetitMakerLaunchTarget(
                PetitMakerHostLaunchMode.DevServer,
                AppendEmbedQuery(customDevUri, hasAssets ? AssetsBaseUrl : null),
                inspection.DistDirectory,
                inspection.AssetsDirectory,
                hasAssets,
                $"开发模式：{customDevUri.GetLeftPart(UriPartial.Authority)}");
        }

        if (preferDevServer)
        {
            var devUri = new Uri(DefaultDevServerUrl);
            return new PetitMakerLaunchTarget(
                PetitMakerHostLaunchMode.DevServer,
                AppendEmbedQuery(devUri, hasAssets ? AssetsBaseUrl : null),
                inspection.DistDirectory,
                inspection.AssetsDirectory,
                hasAssets,
                $"开发模式：{DefaultDevServerUrl}");
        }

        if (inspection.IsDistReady)
        {
            var appUri = AppendEmbedQuery(
                new Uri($"https://{AppVirtualHostName}/index.html"),
                hasAssets ? AssetsBaseUrl : null);

            string hint = hasAssets
                ? "离线静态托管就绪"
                : "离线托管就绪（无美术资源·纯色降级）";

            return new PetitMakerLaunchTarget(
                PetitMakerHostLaunchMode.OfflineVirtualHost,
                appUri,
                inspection.DistDirectory,
                inspection.AssetsDirectory,
                hasAssets,
                hint);
        }

        return new PetitMakerLaunchTarget(
            PetitMakerHostLaunchMode.Unavailable,
            null,
            inspection.DistDirectory,
            inspection.AssetsDirectory,
            hasAssets,
            "未检测到 data/petitmaker-dist/index.html，请构建 Lite 产物或切换 5173 开发服务");
    }

    public static Uri AppendEmbedQuery(Uri baseUri, string? assetsBaseUrl)
    {
        var builder = new UriBuilder(baseUri);
        string existing = builder.Query.TrimStart('?');
        string embedPair = "embed=bpp";
        string assetsPair = !string.IsNullOrWhiteSpace(assetsBaseUrl)
            ? $"assetsBase={Uri.EscapeDataString(assetsBaseUrl)}"
            : string.Empty;

        string query = existing;
        if (!query.Contains("embed=", StringComparison.OrdinalIgnoreCase))
            query = string.IsNullOrEmpty(query) ? embedPair : $"{query}&{embedPair}";

        if (!string.IsNullOrEmpty(assetsPair) && !query.Contains("assetsBase=", StringComparison.OrdinalIgnoreCase))
            query = $"{query}&{assetsPair}";

        builder.Query = query;
        return builder.Uri;
    }

    public static bool TryDetectWebView2RuntimeVersion(out string? version)
    {
        try
        {
            version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return !string.IsNullOrWhiteSpace(version);
        }
        catch
        {
            version = null;
            return false;
        }
    }
}
