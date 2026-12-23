using System.Diagnostics;
using System.Text.RegularExpressions;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

// Unified per-UID scan retention under exports/uid_<UID>/<scanId>/ with nested captures/ subfolder.
// Keeps at most 1 latest succeeded scan and 1 latest failed scan per UID; also reads legacy flat capture roots.
internal sealed partial class MapCaptureStore(string exportRoot, string? legacyCaptureRoot = null)
{
    public const string NestedCapturesDir = "captures";

    [GeneratedRegex(@"\Auid_[a-zA-Z0-9]{1,64}\z")]
    private static partial Regex Bucket();

    [GeneratedRegex(@"\A[0-9]{8}T[0-9]{9}Z-[0-9a-f]{32}(_failed)?\z")]
    private static partial Regex Scan();

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    public static string BucketName(string? uid) =>
        uid is { Length: > 0 and <= 64 } && uid.All(char.IsAsciiLetterOrDigit) ? "uid_" + uid : "uid_default";

    public IEnumerable<string> List()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(exportRoot))
        {
            foreach (var bucketDir in Directory.EnumerateDirectories(exportRoot))
            {
                var bucket = Path.GetFileName(bucketDir);
                if (!Bucket().IsMatch(bucket) || IsLink(bucketDir)) continue;
                foreach (var scanDir in Directory.EnumerateDirectories(bucketDir))
                {
                    var name = Path.GetFileName(scanDir);
                    if (!Scan().IsMatch(name) || IsLink(scanDir)) continue;
                    var nested = Path.Combine(scanDir, NestedCapturesDir);
                    if (Directory.Exists(nested) && !IsLink(nested) && Directory.EnumerateFiles(nested, "tile_*.png").Any())
                    {
                        var id = Path.Combine(bucket, name);
                        if (seen.Add(id)) yield return id;
                    }
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(legacyCaptureRoot) && Directory.Exists(legacyCaptureRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(legacyCaptureRoot))
            {
                var name = Path.GetFileName(directory);
                if (name.StartsWith('.') || IsLink(directory)) continue;
                if (!Bucket().IsMatch(name))
                {
                    if (seen.Add(name)) yield return name;
                    continue;
                }
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if (Scan().IsMatch(Path.GetFileName(child)) && !IsLink(child))
                    {
                        var id = Path.GetRelativePath(legacyCaptureRoot, child);
                        if (seen.Add(id)) yield return id;
                    }
                }
            }
        }
    }

    public string Resolve(string id)
    {
        var parts = id.Split('/', '\\');
        bool validTwo = parts.Length == 2 && Bucket().IsMatch(parts[0]) && Scan().IsMatch(parts[1]);
        bool validOne = parts.Length == 1 && !id.StartsWith('.') && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !Bucket().IsMatch(id);
        if (validTwo)
        {
            var unified = Path.Combine(exportRoot, parts[0], parts[1], NestedCapturesDir);
            if (Directory.Exists(unified) && !IsLink(unified)) return unified;
        }
        if ((validOne || validTwo) && !string.IsNullOrWhiteSpace(legacyCaptureRoot))
        {
            var legacy = Path.Combine(legacyCaptureRoot, id);
            if (Directory.Exists(legacy) && !IsLink(legacy)) return legacy;
        }
        throw new ArgumentException("MapCaptureIdInvalid", nameof(id));
    }

    public string AttachAndPruneSucceeded(string exportDir, string stagingTiles, string? uid, bool keepTiles)
    {
        string capturesDir = string.Empty;
        try
        {
            if (keepTiles && Directory.Exists(stagingTiles))
            {
                var nested = Path.Combine(exportDir, NestedCapturesDir);
                if (Directory.Exists(nested)) Directory.Delete(nested, true);
                Directory.Move(stagingTiles, nested);
                capturesDir = nested;
            }
            else if (Directory.Exists(stagingTiles))
            {
                Directory.Delete(stagingTiles, true);
            }
            PruneBucket(Path.GetDirectoryName(exportDir)!, Path.GetFileName(exportDir), failed: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("MapExportRetentionFailed ErrorType={0}", error.GetType().Name);
        }
        return capturesDir;
    }

    public string PublishFailed(string stagingTiles, string? uid)
    {
        var account = Path.Combine(exportRoot, BucketName(uid));
        var name = Path.GetFileName(stagingTiles) + "_failed";
        var targetScan = Path.Combine(account, name);
        var nested = Path.Combine(targetScan, NestedCapturesDir);
        try
        {
            Directory.CreateDirectory(account);
            if (IsLink(account) || !Scan().IsMatch(name)) throw new IOException("MapCapturePathInvalid");
            Directory.CreateDirectory(targetScan);
            Directory.Move(stagingTiles, nested);
            PruneBucket(account, name, failed: true);
            return nested;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("MapFailedCaptureRetentionFailed ErrorType={0}", error.GetType().Name);
            return Directory.Exists(stagingTiles) ? stagingTiles : string.Empty;
        }
    }

    private static void PruneBucket(string accountDir, string keepName, bool failed)
    {
        if (!Directory.Exists(accountDir) || IsLink(accountDir)) return;
        foreach (var old in Directory.EnumerateDirectories(accountDir))
        {
            var key = Path.GetFileName(old);
            if (!Scan().IsMatch(key) || IsLink(old) || key == keepName) continue;
            bool isOldFailed = key.EndsWith("_failed", StringComparison.Ordinal);
            // Keep 1 latest succeeded AND 1 latest failed per UID: only prune entries of the same outcome class.
            if (failed != isOldFailed) continue;
            try { Directory.Delete(old, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("MapPruneFailed Dir={0} ErrorType={1}", key, ex.GetType().Name);
            }
        }
    }
}

