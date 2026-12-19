using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace BetterPetitPlanet.Integrations;

internal sealed class RemoteAssetCache(AppPathResolver paths, HttpClient client, string[]? sweepExtensions = null)
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(30);
    private long _nextSweep;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<string?> GetAsync(string URL, long maxBytes, TimeSpan TTL, string[] supportedExtensions,
        string? referer, CancellationToken ct)
    {
        if (!Uri.TryCreate(URL, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;

        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
        var gate = _locks[key[0] % _locks.Length];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        string temporary = paths.AppPath($"{key}.{Guid.NewGuid():N}.tmp");
        string? cached = null;
        try
        {
            cached = supportedExtensions.Select(extension => paths.AppPath(key + extension))
                .FirstOrDefault(path => File.Exists(path) && new FileInfo(path).Length > 0);
            if (cached is not null && DateTime.UtcNow - File.GetLastWriteTimeUtc(cached) < TTL)
                return cached;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (referer is not null)
                request.Headers.Referrer = new Uri(referer);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maxBytes)
                return cached;

            string extension = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch
            {
                "image/webp" => ".webp",
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                "image/svg+xml" => ".svg",
                "video/mp4" => ".mp4",
                "video/webm" => ".webm",
                null or "application/octet-stream" => Path.GetExtension(uri.AbsolutePath).ToLowerInvariant(),
                _ => ""
            };
            if (!supportedExtensions.Contains(extension, StringComparer.Ordinal))
                return cached;

            Directory.CreateDirectory(paths.BaseDirectory);
            long total = 0;
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    total += count;
                    if (total > maxBytes)
                        return cached;
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                }
            }
            if (total == 0 || (response.Content.Headers.ContentLength is long expected && total != expected))
                return cached;
            string destination = paths.AppPath(key + extension);
            File.Move(temporary, destination, overwrite: true);
            if (cached is not null && cached != destination)
                JSONStorage.DeleteTemporaryFile(cached);
            SweepExpired(destination, gate, TTL, sweepExtensions ?? supportedExtensions);
            return destination;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Trace.TraceWarning("Integration.AssetUnavailable ErrorType={0}", error.GetType().Name);
            return cached;
        }
        finally
        {
            JSONStorage.DeleteTemporaryFile(temporary);
            gate.Release();
        }
    }

    private void SweepExpired(string written, SemaphoreSlim writerGate, TimeSpan TTL, string[] extensions)
    {
        long now = Environment.TickCount64;
        long nextSweep = Volatile.Read(ref _nextSweep);
        if (now < nextSweep || Interlocked.CompareExchange(ref _nextSweep,
            now + (long)SweepInterval.TotalMilliseconds, nextSweep) != nextSweep)
            return;

        var cutoff = DateTime.UtcNow - TTL;
        try
        {
            foreach (var file in Directory.EnumerateFiles(paths.BaseDirectory))
            {
                string extension = Path.GetExtension(file);
                if (string.Equals(file, written, StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    !extensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                    continue;

                var gate = _locks[char.ToUpperInvariant(Path.GetFileName(file)[0]) % _locks.Length];
                bool alreadyOwned = gate == writerGate;
                if (!alreadyOwned && !gate.Wait(0))
                    continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        JSONStorage.DeleteTemporaryFile(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("Integration.CleanupFailed ErrorType={0}", error.GetType().Name);
                }
                finally
                {
                    if (!alreadyOwned)
                        gate.Release();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Integration.CleanupFailed ErrorType={0}", error.GetType().Name);
        }
    }
}
