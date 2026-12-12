using System.Security.Cryptography;

namespace BetterPetitPlanet.UpdateCore;

public sealed record DownloadProgress(
    string Label,
    long BytesReceived,
    long TotalBytes,
    string? SourceUrl)
{
    public double Percentage => TotalBytes > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes * 100.0, 0.0, 100.0)
        : 0.0;
}

public sealed class PackageDownloader
{
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(45);
    private readonly HttpClient _httpClient;

    public PackageDownloader(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? CreateDownloadHttpClient();
    }

    public static HttpClient CreateDownloadHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BetterPetitPlanet-Updater/1.0");
        return client;
    }

    public async Task<string> DownloadPackageAsync(
        PackageAsset asset,
        string destinationFilePath,
        string label,
        string? manifestBaseDirectory,
        bool useMirror,
        string? customMirror,
        IEnumerable<string>? manifestMirrors,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Support local file source (for offline / pre-release local testing)
        if (TryResolveLocalAssetPath(asset.Url, manifestBaseDirectory, out var localAssetPath))
        {
            if (!File.Exists(localAssetPath))
            {
                throw new FileNotFoundException($"本地资源包不存在：{localAssetPath}", localAssetPath);
            }

            var totalBytes = new FileInfo(localAssetPath).Length;
            progress?.Report(new DownloadProgress(label, 0, totalBytes, localAssetPath));
            File.Copy(localAssetPath, destinationFilePath, overwrite: true);
            progress?.Report(new DownloadProgress(label, totalBytes, totalBytes, localAssetPath));
            await VerifySha256Async(destinationFilePath, asset.Sha256, label, cancellationToken).ConfigureAwait(false);
            return destinationFilePath;
        }

        var candidates = ManifestClient.BuildCandidateUrls(asset.Url, useMirror, customMirror, manifestMirrors);
        var tempPath = destinationFilePath + ".download";
        Exception? lastException = null;

        foreach (var candidateUrl in candidates)
        {
            try
            {
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headerCts.CancelAfter(HeaderTimeout);

                using var response = await _httpClient.GetAsync(
                    candidateUrl, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? asset.SizeBytes;
                await using (var sourceStream = await response.Content.ReadAsStreamAsync(headerCts.Token).ConfigureAwait(false))
                await using (var targetStream = new FileStream(
                    tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    var lastReportTicks = 0L;
                    int read;
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        readCts.CancelAfter(ReadStallTimeout);
                        read = await sourceStream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        await targetStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        received += read;

                        var nowTicks = Environment.TickCount64;
                        if (nowTicks - lastReportTicks >= 100 || received == totalBytes)
                        {
                            lastReportTicks = nowTicks;
                            progress?.Report(new DownloadProgress(label, received, totalBytes, candidateUrl));
                        }
                    }

                    progress?.Report(new DownloadProgress(label, received, totalBytes, candidateUrl));
                }

                await VerifySha256Async(tempPath, asset.Sha256, label, cancellationToken).ConfigureAwait(false);

                if (File.Exists(destinationFilePath))
                {
                    File.Delete(destinationFilePath);
                }

                File.Move(tempPath, destinationFilePath);
                return destinationFilePath;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteFile(tempPath);
                lastException = ex;
            }
        }

        throw new IOException(
            $"下载 {label} 失败（已尝试 {candidates.Count} 个源）：{lastException?.Message}",
            lastException);
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static async Task VerifySha256Async(
        string filePath,
        string? expectedSha256,
        string label,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return;
        }

        var actual = await ComputeSha256Async(filePath, cancellationToken).ConfigureAwait(false);
        var expected = expectedSha256.Trim().ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"{label} SHA-256 校验失败：期望 {expected}，实际 {actual}");
        }
    }

    private static bool TryResolveLocalAssetPath(
        string url,
        string? manifestBaseDirectory,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
            {
                resolvedPath = uri.LocalPath;
                return true;
            }

            return false;
        }

        if (!string.IsNullOrWhiteSpace(manifestBaseDirectory))
        {
            resolvedPath = Path.GetFullPath(Path.Combine(manifestBaseDirectory, url));
            return true;
        }

        return false;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure for temporary download files.
        }
    }
}
