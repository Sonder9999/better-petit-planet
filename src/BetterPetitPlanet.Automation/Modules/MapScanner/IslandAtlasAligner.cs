using System.Text.Json;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

// Keep the raw scan and its measured grid intact. Publish the aligned pair together by directory rename.
internal sealed class IslandAtlasAligner(AppPathResolver paths, VisionOverrides vision) : IIslandAtlasAligner
{
    private const int PixelsPerCell = 32;
    private const string Registration = "live_registration.json";
    private const string Stitched = "live_stitched.png";
    private const string Square = "live_stitched_square.png";

    public IslandAtlasBinding? Align(string? directory, MapRevision revision,
        Action<IslandAtlasBinding, Action> commit, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        directory ??= LatestScan();
        if (directory is null) return null;
        directory = Path.GetFullPath(directory);
        if (revision.Atlas is { } existing &&
            string.Equals(Path.GetDirectoryName(existing.DirectoryPath), directory, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(existing.DirectoryPath, Registration)) &&
            File.Exists(Path.Combine(existing.DirectoryPath, Square))) return existing;
        var summary = JsonSerializer.Deserialize<RegistrationSummary>(File.ReadAllBytes(Path.Combine(directory, Registration)));
        if (summary is null) return null;

        var fusion = revision.FusedTerrain;
        using var image = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(directory, Stitched)), ImreadModes.Color);
        if (image.Empty()) return null;
        using var mask = LoadMask(directory, image);
        var thresholds = vision.Current;

        ChunkGrid? measured = summary.ChunkGrid;
        if (measured is not { XLines.Length: >= 3, YLines.Length: >= 3 } ||
            !ValidAxis(measured.XLines) || !ValidAxis(measured.YLines) ||
            measured.AspectRatioYOverX is < 0.75 or > 1.05)
        {
            measured = MapChunkGridDetector.DetectChunkGrid(image, thresholds: thresholds);
        }
        if (measured is not { XLines.Length: >= 3, YLines.Length: >= 3 } ||
            !ValidAxis(measured.XLines) || !ValidAxis(measured.YLines))
            return null;

        var alignment = MapWorldRegistration.Align(image, mask, measured, fusion.Grid,
            fusion.CoastGround, fusion.Layers, thresholds, stop);
        if (alignment is null || !double.IsFinite(alignment.Score) || alignment.Score is <= 0 or > 2)
            return null;

        stop.ThrowIfCancellationRequested();
        var (square, valid, lines) = MapChunkGridDetector.RectifyToSquareChunks(image, alignment.Grid, PixelsPerCell, mask, thresholds);
        using var atlas = square;
        using var validity = valid;
        using var gridLines = lines;
        if (!Cv2.ImEncode(".png", atlas, out var png)) throw new IOException("MapImageEncodingFailed");

        var id = Guid.NewGuid().ToString("N");
        string output = Path.Combine(directory, "atlas-" + id);
        string staging = Path.Combine(directory, ".pending-" + id);
        var binding = new IslandAtlasBinding(revision.RevisionId, output, Path.Combine(output, Square), PixelsPerCell);
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllBytes(Path.Combine(staging, Square), png);
            File.WriteAllBytes(Path.Combine(staging, Registration), JsonSerializer.SerializeToUtf8Bytes(summary with
            {
                ChunkGrid = alignment.Grid, WorldAlignment = alignment, RevisionId = revision.RevisionId
            }));
            commit(binding, () => Directory.Move(staging, output));
            return binding;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                File.Delete(Path.Combine(staging, Square));
                File.Delete(Path.Combine(staging, Registration));
                Directory.Delete(staging);
            }
        }
    }

    private string? LatestScan()
    {
        string root = paths.DataPath("map-scanner/exports");
        if (!Directory.Exists(root)) return null;
        var candidates = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;
            if (File.Exists(Path.Combine(dir, Registration)) && File.Exists(Path.Combine(dir, Stitched)))
            {
                candidates.Add(dir);
                continue;
            }
            if (name.StartsWith("uid_", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var child in Directory.EnumerateDirectories(dir))
                {
                    var cname = Path.GetFileName(child);
                    if (!cname.StartsWith('.') && !cname.EndsWith("_failed", StringComparison.Ordinal) &&
                        File.Exists(Path.Combine(child, Registration)) && File.Exists(Path.Combine(child, Stitched)))
                        candidates.Add(child);
                }
            }
        }
        return candidates.OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).FirstOrDefault();
    }

    private static bool ValidAxis(double[] lines) =>
        lines.All(double.IsFinite) && lines.Zip(lines.Skip(1)).All(pair => pair.First < pair.Second);

    private static Mat LoadMask(string directory, Mat image)
    {
        string file = Path.Combine(directory, "live_valid_mask.png");
        if (File.Exists(file))
        {
            var mask = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Grayscale);
            if (!mask.Empty() && mask.Size() == image.Size()) return mask;
            mask.Dispose();
        }
        // Older exports can lack a validity mask.
        using var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        return gray.Threshold(0, 255, ThresholdTypes.Binary);
    }
}
