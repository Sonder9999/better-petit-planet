using System.Diagnostics;
using System.Text.Json;

namespace BetterPetitPlanet.Core.Vision;

/// <summary>Publishes immutable revisions of the shared vision settings.</summary>
public sealed class VisionOverrides
{
    private static readonly JsonSerializerOptions JSONOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly AppPathResolver _paths;
    private readonly object _gate = new();
    private AppDataSnapshot? _snapshot;
    private VisionThresholds _current = VisionThresholds.Empty;

    public VisionOverrides(AppPathResolver paths)
    {
        _paths = paths;
        Reload();
    }

    public VisionThresholds Current
    {
        get
        {
            var snapshot = _paths.GetDataSnapshot();
            if (!ReferenceEquals(Volatile.Read(ref _snapshot), snapshot))
                lock (_gate)
                {
                    snapshot = _paths.GetDataSnapshot();
                    if (!ReferenceEquals(_snapshot, snapshot))
                        ReloadCore(snapshot);
                }
            return Volatile.Read(ref _current);
        }
    }

    public void Reload()
    {
        lock (_gate)
            ReloadCore(_paths.GetDataSnapshot(refresh: true));
    }

    private void ReloadCore(AppDataSnapshot snapshot)
    {
        var defaults = Read(snapshot.AssetPath("Data/vision-overrides.json"));
        var user = Read(_paths.ConfigPath("vision-overrides.json"));
        var thresholds = defaults?.Thresholds ?? [];
        var HSV = defaults?.HSV ?? [];
        foreach (var (key, value) in user?.Thresholds ?? [])
            thresholds[key] = value;
        foreach (var (key, value) in user?.HSV ?? [])
            HSV[key] = value;
        Volatile.Write(ref _current, new VisionThresholds(thresholds, HSV));
        Volatile.Write(ref _snapshot, snapshot);
    }

    private static OverrideData? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<OverrideData>(stream, JSONOptions);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // An override file is optional.
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("VisionAssetUnavailable AssetKind=VisionOverrides ErrorType={0}", error.GetType().Name);
        }

        return null;
    }

    private sealed record OverrideData(Dictionary<string, double>? Thresholds, Dictionary<string, HSVOverride>? HSV);
}

internal sealed record HSVOverride(int[]? Lower, int[]? Upper);
public readonly record struct HSVColor(double Hue, double Saturation, double Value);

public sealed class VisionThresholds
{
    private readonly Dictionary<string, double> _thresholds;
    private readonly Dictionary<string, HSVOverride> _hsv;

    internal VisionThresholds(Dictionary<string, double> thresholds, Dictionary<string, HSVOverride> hsv)
    {
        _thresholds = thresholds;
        _hsv = hsv;
    }

    public static VisionThresholds Empty { get; } = new([], []);

    public double Number(string key, double fallback, double min = 0, double max = 1) =>
        _thresholds.TryGetValue(key, out double value) && value >= min && value <= max ? value : fallback;

    public bool TryGetColor(string key, out HSVColor lower, out HSVColor upper)
    {
        if (_hsv.TryGetValue(key, out var value) && value is { Lower: [var h1, var s1, var v1], Upper: [var h2, var s2, var v2] } &&
            h1 >= 0 && h2 <= 180 && h1 <= h2 &&
            s1 >= 0 && s2 <= 255 && s1 <= s2 &&
            v1 >= 0 && v2 <= 255 && v1 <= v2)
        {
            lower = new(h1, s1, v1);
            upper = new(h2, s2, v2);
            return true;
        }

        lower = upper = default;
        return false;
    }
}
