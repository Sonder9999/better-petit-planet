using System.Net;
using System.Text.Json;

namespace BetterPetitPlanet.UpdateCore;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    ManifestNotFound,
    Error
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    ReleaseManifest? Manifest,
    string? ResolvedSource,
    string? Message);

public sealed class ManifestClient
{
    public const string DefaultRepository = "Sonder9999/better-petit-planet";
    public const string DefaultManifestUrl =
        "https://github.com/Sonder9999/better-petit-planet/releases/latest/download/manifest.json";

    public static readonly string[] DefaultMirrors =
    [
        "https://ghfast.top/",
        "https://gh-proxy.com/"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;

    public ManifestClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? CreateDefaultHttpClient();
    }

    public static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BetterPetitPlanet-Updater/1.0");
        return client;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string currentVersion,
        string? manifestUrlOrPath = null,
        bool useMirror = true,
        string? customMirror = null,
        CancellationToken cancellationToken = default)
    {
        var target = string.IsNullOrWhiteSpace(manifestUrlOrPath)
            ? DefaultManifestUrl
            : manifestUrlOrPath.Trim();

        try
        {
            var (manifest, resolvedSource, notFound) = await FetchManifestAsync(
                target, useMirror, customMirror, cancellationToken).ConfigureAwait(false);

            if (notFound)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.ManifestNotFound,
                    currentVersion,
                    null,
                    resolvedSource,
                    "远端尚未发布包含 manifest.json 的更新清单，请等待新版 Release 发布或指定本地清单进行测试。");
            }

            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Error,
                    currentVersion,
                    null,
                    resolvedSource,
                    "更新清单格式无效或缺少版本号。");
            }

            var isNewer = SemanticVersionComparer.IsNewer(manifest.Version, currentVersion);
            return new UpdateCheckResult(
                isNewer ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate,
                currentVersion,
                manifest,
                resolvedSource,
                isNewer
                    ? $"发现新版本 v{manifest.Version.TrimStart('v', 'V')}"
                    : $"当前已是最新版本 (v{currentVersion.TrimStart('v', 'V')})");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Error,
                currentVersion,
                null,
                target,
                $"检查更新失败：{ex.Message}");
        }
    }

    public async Task<(ReleaseManifest? Manifest, string ResolvedSource, bool NotFound)> FetchManifestAsync(
        string manifestUrlOrPath,
        bool useMirror = true,
        string? customMirror = null,
        CancellationToken cancellationToken = default)
    {
        if (TryResolveLocalPath(manifestUrlOrPath, out var localPath))
        {
            if (!File.Exists(localPath))
            {
                return (null, localPath, true);
            }

            await using var stream = File.OpenRead(localPath);
            var localManifest = await JsonSerializer.DeserializeAsync<ReleaseManifest>(
                stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            return (localManifest, localPath, false);
        }

        var candidates = BuildCandidateUrls(manifestUrlOrPath, useMirror, customMirror, DefaultMirrors);
        Exception? lastException = null;
        var sawNotFound = false;

        foreach (var candidateUrl in candidates)
        {
            try
            {
                using var response = await _httpClient.GetAsync(
                    candidateUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    sawNotFound = true;
                    continue;
                }

                response.EnsureSuccessStatusCode();
                await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var manifest = await JsonSerializer.DeserializeAsync<ReleaseManifest>(
                    contentStream, JsonOptions, cancellationToken).ConfigureAwait(false);
                return (manifest, candidateUrl, false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
        }

        if (sawNotFound && lastException is null)
        {
            return (null, manifestUrlOrPath, true);
        }

        if (lastException is not null)
        {
            throw lastException;
        }

        return (null, manifestUrlOrPath, sawNotFound);
    }

    public static IReadOnlyList<string> BuildCandidateUrls(
        string originalUrl,
        bool useMirror,
        string? customMirror,
        IEnumerable<string>? manifestMirrors)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(string url)
        {
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
            {
                result.Add(url);
            }
        }

        var isGitHubUrl = originalUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase);

        if (useMirror && isGitHubUrl)
        {
            if (!string.IsNullOrWhiteSpace(customMirror))
            {
                AddUnique(ApplyMirrorPrefix(customMirror, originalUrl));
            }

            if (manifestMirrors is not null)
            {
                foreach (var mirror in manifestMirrors)
                {
                    if (!string.IsNullOrWhiteSpace(mirror))
                    {
                        AddUnique(ApplyMirrorPrefix(mirror, originalUrl));
                    }
                }
            }

            foreach (var mirror in DefaultMirrors)
            {
                AddUnique(ApplyMirrorPrefix(mirror, originalUrl));
            }
        }

        AddUnique(originalUrl);
        return result;
    }

    public static string ApplyMirrorPrefix(string mirrorPrefix, string targetUrl)
    {
        var normalized = mirrorPrefix.Trim().TrimEnd('/') + "/";
        return normalized + targetUrl;
    }

    public static bool TryResolveLocalPath(string input, out string localPath)
    {
        localPath = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
            {
                localPath = uri.LocalPath;
                return true;
            }

            return false;
        }

        localPath = Path.GetFullPath(input);
        return true;
    }
}
