using System.Security.Cryptography;

namespace BetterPetitPlanet.Integrations.Update;

public sealed record DownloadProgress(long BytesReceived, long TotalBytes)
{
    public double Percentage => TotalBytes > 0 ? Math.Clamp(100.0 * BytesReceived / TotalBytes, 0, 100) : 0;
}

public sealed class PackageDownloader(AppPathResolver paths, HttpClient client)
{
    internal const long MaxZIPBytes = 2L * 1024 * 1024 * 1024;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);
    internal TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(25);
    internal TimeSpan ReadStallTimeout { get; init; } = TimeSpan.FromSeconds(45);

    public async Task<string> DownloadPackageAsync(
        PackageAsset asset, string stageRelativePath, ManifestLocation location,
        bool useMirrors = true, string? customMirror = null, IEnumerable<string>? releaseMirrors = null,
        IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var (localFile, remote) = ResolveSource(asset, location);

        string destination = paths.UpdatePath(stageRelativePath);
        string? directory = Path.GetDirectoryName(destination);
        UpdateFilePaths.EnsureNoReparsePoints(destination);
        Directory.CreateDirectory(directory!);
        var stage = new AppPathResolver(directory!);
        string temporary = stage.AppPath($"{Guid.NewGuid():N}.download");

        try
        {
            if (localFile is not null)
            {
                UpdateFilePaths.EnsureNoReparsePoints(localFile);
                await using var input = File.OpenRead(localFile);
                await CopyVerifiedAsync(input, input.Length, temporary, asset, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await DownloadRemoteAsync(remote!, asset, temporary, useMirrors, customMirror, releaseMirrors, progress,
                    cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        finally
        {
            JSONStorage.DeleteTemporaryFile(temporary);
        }
    }

    public Task<string> DownloadFileAsync(
        PackageFileAsset file, string stageRelativePath, ManifestLocation location,
        bool useMirrors = true, string? customMirror = null, IEnumerable<string>? releaseMirrors = null,
        IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var single = new PackageAsset
        {
            FileName = file.FileName,
            URL = file.URL,
            SHA256 = file.SHA256,
            SizeBytes = file.SizeBytes
        };
        return DownloadPackageAsync(single, stageRelativePath, location, useMirrors, customMirror, releaseMirrors,
            progress, cancellationToken);
    }

    internal static void ValidateAssetSources(PackageAsset asset, ManifestLocation location)
    {
        if (asset.HasMultiFilePayload)
        {
            foreach (var file in asset.Files!)
            {
                if (file is null || string.IsNullOrWhiteSpace(file.EffectiveRelativePath))
                    throw new InvalidDataException("Update.InvalidPackage");
                UpdateFilePaths.NormalizeRelative(file.EffectiveRelativePath);
                ResolveSource(new PackageAsset
                {
                    FileName = file.FileName,
                    URL = file.URL,
                    SHA256 = file.SHA256,
                    SizeBytes = file.SizeBytes
                }, location);
            }
            return;
        }
        ResolveSource(asset, location);
    }

    internal static async Task<bool> HasMatchingDigestAsync(string filePath, string expectedDigest, CancellationToken ct)
    {
        if (!IsSHA256(expectedDigest) || !File.Exists(filePath))
            return false;
        UpdateFilePaths.EnsureNoReparsePoints(filePath);
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            hash.AppendData(buffer, 0, count);
        return CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(expectedDigest));
    }

    internal static (string? LocalFile, Uri? RemoteURL) ResolveSource(PackageAsset asset, ManifestLocation location)
    {
        if (!IsSHA256(asset.SHA256) || asset.SizeBytes < 0 || asset.SizeBytes > MaxZIPBytes ||
            string.IsNullOrWhiteSpace(asset.URL) || asset.URL.Any(char.IsControl))
            throw new InvalidDataException("Update.InvalidPackage");

        if (Uri.TryCreate(asset.URL, UriKind.Absolute, out var absolute))
        {
            if (absolute.IsWellFormedOriginalString() && ManifestClient.IsHTTPURL(absolute))
                return (null, absolute);
        }
        else if (location.LocalFiles is { } files)
        {
            try
            {
                string local = files.AppPath(asset.URL);
                UpdateFilePaths.NormalizeRelative(Path.GetRelativePath(files.BaseDirectory, local));
                return (local, null);
            }
            catch (ArgumentException error) { throw new InvalidDataException("Update.InvalidPackage", error); }
        }
        else if (Uri.IsWellFormedUriString(asset.URL, UriKind.Relative) &&
            Uri.TryCreate(location.RemoteURL, asset.URL, out var relative) && ManifestClient.IsHTTPURL(relative))
        {
            return (null, relative);
        }
        throw new InvalidDataException("Update.InvalidPackage");
    }

    private async Task DownloadRemoteAsync(
        Uri original, PackageAsset asset, string temporary, bool useMirrors, string? customMirror,
        IEnumerable<string>? releaseMirrors, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        Exception? failure = null;
        foreach (Uri candidate in ManifestClient.CandidateURLs(original, useMirrors, customMirror, releaseMirrors))
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HeaderTimeout);
            try
            {
                using var response = await client.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                await CopyVerifiedAsync(input, response.Content.Headers.ContentLength, temporary, asset, progress, ct, ReadStallTimeout)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
            {
                failure = error;
                JSONStorage.DeleteTemporaryFile(temporary);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (failure is InvalidDataException invalidPackage)
            throw invalidPackage;
        throw new IOException("Update.DownloadFailed", failure);
    }

    private static async Task CopyVerifiedAsync(
        Stream input, long? contentLength, string target, PackageAsset asset,
        IProgress<DownloadProgress>? progress, CancellationToken ct, TimeSpan? stallTimeout = null)
    {
        long limit = asset.SizeBytes > 0 ? asset.SizeBytes : MaxZIPBytes;
        if (contentLength > limit || (asset.SizeBytes > 0 && contentLength is long length && length != asset.SizeBytes))
            throw new InvalidDataException("Update.PackageSizeMismatch");

        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[81920];
        long total = asset.SizeBytes > 0 ? asset.SizeBytes : contentLength ?? 0;
        long received = 0;
        progress?.Report(new(0, total));
        long lastReport = Environment.TickCount64;
        // Time only outstanding network reads. Disk writes and the total transfer have no deadline.
        using var read = stallTimeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        while (true)
        {
            read?.CancelAfter(stallTimeout.GetValueOrDefault());
            int count = await input.ReadAsync(block, read?.Token ?? ct).ConfigureAwait(false);
            read?.CancelAfter(Timeout.InfiniteTimeSpan);
            if (count == 0)
                break;
            received += count;
            if (received > limit)
                throw new InvalidDataException("Update.PackageSizeMismatch");
            hash.AppendData(block, 0, count);
            await output.WriteAsync(block.AsMemory(0, count), ct).ConfigureAwait(false);
            long now = Environment.TickCount64;
            if (received != total && now - lastReport >= ProgressInterval.TotalMilliseconds)
            {
                progress?.Report(new(received, total));
                lastReport = now;
            }
        }
        if ((contentLength is long expected && received != expected) || (asset.SizeBytes > 0 && received != asset.SizeBytes))
            throw new InvalidDataException("Update.PackageSizeMismatch");
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(asset.SHA256)))
            throw new InvalidDataException("Update.PackageDigestMismatch");
        output.Flush(flushToDisk: true);
        progress?.Report(new(received, total));
    }

    internal static bool IsSHA256(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit);
}
