using System.Net;
using System.Text.Json;

namespace BetterPetitPlanet.Integrations.Update;

public enum UpdateCheckStatus { UpToDate, UpdateAvailable, ManifestNotFound, Error }

public sealed record ManifestLocation(Uri? RemoteURL, AppPathResolver? LocalFiles);
public sealed record FetchedManifest(ReleaseManifest Manifest, ManifestLocation Location);
public sealed record UpdateCheckResult(UpdateCheckStatus Status, FetchedManifest? Release = null, string? LocalizationKey = null);

public sealed class ManifestClient(AppPathResolver paths, HttpClient client)
{
    public const string DefaultManifestURL =
        "https://github.com/Sonder9999/better-petit-planet/releases/latest/download/manifest.json";
    public const string DefaultBetaManifestURL =
        "https://github.com/Sonder9999/better-petit-planet/releases/download/beta/manifest.json";
    private const int MaxManifestBytes = 1024 * 1024;

    public async Task<FetchedManifest?> FetchManifestAsync(
        string? source = null, string channel = "stable", bool useMirrors = true, string? customMirror = null,
        CancellationToken cancellationToken = default)
    {
        source = string.IsNullOrWhiteSpace(source)
            ? (string.Equals(channel, "beta", StringComparison.OrdinalIgnoreCase) ? DefaultBetaManifestURL : DefaultManifestURL)
            : source.Trim();

        bool hasAbsoluteURL = Uri.TryCreate(source, UriKind.Absolute, out var uri);
        if (Path.IsPathFullyQualified(source) || !hasAbsoluteURL || uri!.IsFile)
        {
            string file = paths.ResolveConfiguredPath(uri is { IsFile: true } ? uri.LocalPath : source);
            if (!File.Exists(file))
                return null;
            await using var stream = File.OpenRead(file);
            return await ReadAsync(stream, channel, new(null, new AppPathResolver(Path.GetDirectoryName(file)!)),
                cancellationToken).ConfigureAwait(false);
        }
        if (!IsHTTPURL(uri))
            throw new InvalidDataException("Update.InvalidManifest");

        Exception? failure = null;
        foreach (Uri candidate in CandidateURLs(uri, useMirrors, customMirror))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await client.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    continue;
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                return await ReadAsync(stream, channel, new(uri, null), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
            {
                failure = error;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return failure is null ? null : throw new IOException("Update.ManifestUnavailable", failure);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string currentVersion, string? source = null, string channel = "stable", bool useMirrors = true,
        string? customMirror = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var release = await FetchManifestAsync(source, channel, useMirrors, customMirror, cancellationToken)
                .ConfigureAwait(false);
            if (release is null)
                return new(UpdateCheckStatus.ManifestNotFound, LocalizationKey: "Update.ManifestNotFound");
            var manifest = release.Manifest;
            return new(manifest.Packages.App is not null && SemanticVersionComparer.IsNewer(manifest.Version, currentVersion)
                ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate, release);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidDataException
            or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(UpdateCheckStatus.Error, LocalizationKey: "Update.ManifestUnavailable");
        }
    }

    private static async Task<FetchedManifest> ReadAsync(Stream stream, string channel, ManifestLocation location,
        CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(block, ct).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaxManifestBytes)
                throw new InvalidDataException("Update.InvalidManifest");
            buffer.Write(block, 0, count);
        }
        buffer.Position = 0;
        using var reader = new StreamReader(buffer);
        var manifest = ReleaseManifest.Parse(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
        if (!string.Equals(manifest.Channel, channel, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Update.ChannelMismatch");
        foreach (var (_, asset) in manifest.Packages.Enumerate())
            PackageDownloader.ValidateAssetSources(asset, location);
        return new(manifest, location);
    }

    internal static bool IsHTTPURL(Uri uri) => uri.UserInfo.Length == 0 &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    internal static IEnumerable<Uri> CandidateURLs(
        Uri original, bool useMirrors, string? customMirror, IEnumerable<string>? releaseMirrors = null)
    {
        var seen = new HashSet<Uri> { original };
        if (useMirrors)
            foreach (string? prefix in new[] { customMirror }.Concat(releaseMirrors ?? []))
            {
                if (!Uri.TryCreate(prefix, UriKind.Absolute, out var mirror) || !IsHTTPURL(mirror) ||
                    mirror.Query.Length != 0 || mirror.Fragment.Length != 0)
                    continue;
                var URL = new Uri(mirror.AbsoluteUri.TrimEnd('/') + "/" + original.AbsoluteUri);
                if (seen.Add(URL))
                    yield return URL;
            }
        yield return original;
    }
}
