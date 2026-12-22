using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using Newtonsoft.Json;
using OpenCvSharp;
using Scanner = BetterPetitPlanet.GameTask.MapScanner;
using Reconstruct = BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Terrain = BetterPetitPlanet.GameTask.MapScanner.Reconstruct.IslandTerrainDiagnostics;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

public sealed record AtlasPoint(Anchor Landmark, double PixelX, double PixelY);

/// <summary>Independently surveyed pixel correspondences bind older, unsigned scans.</summary>
public sealed record IslandAtlasBinding(string Directory, string SnapshotDigest,
    ImmutableArray<AtlasPoint> Points, double MaxErrorCells = .5)
{
    public const string RegistrationFileName = "live_registration.json";
    public const string StitchedSquareFileName = "live_stitched_square.png";
    public const string StitchedImageFileName = "live_stitched.png";
    public const string ValidMaskFileName = "live_valid_mask.png";
    private static readonly object AlignmentLock = new();

    public static string? ResolveAtlasDirectory(string? preferredOutputDir = null)
    {
        if (HasAtlasPair(preferredOutputDir))
            return Path.GetFullPath(preferredOutputDir!);

        string installDefault = Path.Combine(AppPathResolver.InstallRoot, "data", "map_scanner", "output");
        if (HasAtlasPair(installDefault))
            return Path.GetFullPath(installDefault);

        string baseDir = AppContext.BaseDirectory;
        string localDefault = Path.Combine(baseDir, "data", "map_scanner", "output");
        if (HasAtlasPair(localDefault))
            return Path.GetFullPath(localDefault);

        string? cursor = baseDir;
        for (int depth = 0; depth < 9 && !string.IsNullOrEmpty(cursor); depth++)
        {
            string direct = Path.Combine(cursor, "data", "map_scanner", "output");
            if (HasAtlasPair(direct))
                return Path.GetFullPath(direct);

            string rel = Path.Combine(cursor, "release", "data", "map_scanner", "output");
            if (HasAtlasPair(rel))
                return Path.GetFullPath(rel);

            cursor = System.IO.Directory.GetParent(cursor)?.FullName;
        }

        return null;
    }

    public static string? ResolveAtlasImagePath(string? preferredOutputDir = null)
    {
        string? dir = ResolveAtlasDirectory(preferredOutputDir);
        if (!string.IsNullOrEmpty(dir))
        {
            string squareInDir = Path.Combine(dir, StitchedSquareFileName);
            if (File.Exists(squareInDir))
                return squareInDir;
        }

        if (!string.IsNullOrWhiteSpace(preferredOutputDir))
        {
            string directImg = Path.Combine(preferredOutputDir, StitchedSquareFileName);
            if (File.Exists(directImg)) return Path.GetFullPath(directImg);
        }

        string installImg = Path.Combine(AppPathResolver.InstallRoot, "data", "map_scanner", "output", StitchedSquareFileName);
        if (File.Exists(installImg)) return Path.GetFullPath(installImg);

        string? cursor = AppContext.BaseDirectory;
        for (int depth = 0; depth < 9 && !string.IsNullOrEmpty(cursor); depth++)
        {
            string p1 = Path.Combine(cursor, "data", "map_scanner", "output", StitchedSquareFileName);
            if (File.Exists(p1)) return Path.GetFullPath(p1);
            string p2 = Path.Combine(cursor, "release", "data", "map_scanner", "output", StitchedSquareFileName);
            if (File.Exists(p2)) return Path.GetFullPath(p2);
            cursor = System.IO.Directory.GetParent(cursor)?.FullName;
        }
        return null;
    }

    public static IslandAtlasBinding? TryEnsureWorldAligned(
        string? directory,
        string snapshotDigest,
        GridSpec spec,
        Reconstruct.GameCacheFusionResult? fusion,
        CancellationToken ct = default,
        double maxErrorCells = 0.5,
        IReadOnlySet<GridCell>? dockMask = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(snapshotDigest))
            return null;

        lock (AlignmentLock)
        {
            string fullDir = Path.GetFullPath(directory);
            string regPath = Path.Combine(fullDir, RegistrationFileName);
            string expectedMapKey = fusion?.Snapshot.MapKey.Prefix ?? string.Empty;

            bool existingMapKeyMatches = true;
            if (!string.IsNullOrEmpty(expectedMapKey) && File.Exists(regPath))
            {
                try
                {
                    using var checkDoc = JsonDocument.Parse(File.ReadAllBytes(regPath));
                    if (checkDoc.RootElement.TryGetProperty("WorldAlignment", out var wa) &&
                        wa.ValueKind == JsonValueKind.Object &&
                        wa.TryGetProperty("MapKeyPrefix", out var mkEl) &&
                        mkEl.ValueKind == JsonValueKind.String &&
                        mkEl.GetString() is { Length: > 0 } recordedKey &&
                        !string.Equals(recordedKey, expectedMapKey, StringComparison.OrdinalIgnoreCase))
                    {
                        existingMapKeyMatches = false;
                        Serilog.Log.Information(
                            "Existing map scan alignment targets {RecordedMap}, re-aligning on demand for {ExpectedMap} in {Dir}",
                            recordedKey, expectedMapKey, fullDir);
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Could not inspect existing registration metadata in {Dir}", fullDir);
                }
            }

            if (existingMapKeyMatches)
            {
                var existing = TryCreateWorldAligned(fullDir, snapshotDigest, spec, maxErrorCells);
                if (existing is not null)
                {
                    try
                    {
                        existing.Read(snapshotDigest, spec);
                        return existing;
                    }
                    catch (InvalidDataException ex)
                    {
                        Serilog.Log.Information(
                            "Existing map scan alignment does not match current cache {Width}x{Height} ({Reason}); re-aligning from raw scan in {Dir}",
                            spec.Width, spec.Height, ex.Message, fullDir);
                    }
                }
            }

            if (fusion is null)
                return null;

            try
            {
                string stitchedPath = Path.Combine(fullDir, StitchedImageFileName);
                if (!File.Exists(regPath) || !File.Exists(stitchedPath))
                {
                    Serilog.Log.Warning(
                        "On-demand map scan alignment skipped: missing {RegExists}/{StitchedExists} in {Dir}",
                        File.Exists(regPath) ? "ok" : RegistrationFileName,
                        File.Exists(stitchedPath) ? "ok" : StitchedImageFileName,
                        fullDir);
                    return null;
                }

                var summary = JsonConvert.DeserializeObject<Scanner.RegistrationSummary>(File.ReadAllText(regPath));
                if (summary is null)
                {
                    Serilog.Log.Warning("On-demand map scan alignment failed: empty registration json in {Dir}", fullDir);
                    return null;
                }

                using var stitched = DecodeColorImage(stitchedPath);
                if (stitched is null || stitched.Empty())
                {
                    Serilog.Log.Warning("On-demand map scan alignment failed: could not decode {Path}", stitchedPath);
                    return null;
                }

                Scanner.ChunkGrid? measuredGrid = summary.ChunkGrid;
                if (measuredGrid is not null &&
                    (measuredGrid.AspectRatioYOverX < 0.75 || measuredGrid.AspectRatioYOverX > 1.05))
                {
                    Serilog.Log.Information(
                        "On-demand map scan alignment: cached ChunkGrid has implausible aspect ratio {Ratio:F3} ({Cx}x{Cy}) in {Dir}, re-detecting from raw stitched scan",
                        measuredGrid.AspectRatioYOverX, measuredGrid.ChunksX, measuredGrid.ChunksY, fullDir);
                    measuredGrid = null;
                }
                if (measuredGrid is null)
                {
                    Serilog.Log.Information("On-demand map scan alignment: ChunkGrid missing in {Dir}, detecting from raw stitched scan", fullDir);
                    measuredGrid = Scanner.MapChunkGridDetector.DetectChunkGrid(stitched);
                    if (measuredGrid is null)
                    {
                        Serilog.Log.Warning("On-demand map scan alignment failed: could not detect 16x16 chunk grid in {Dir}", fullDir);
                        return null;
                    }
                }

                using var validMask = LoadOrBuildValidMask(fullDir, stitched);
                var effectiveDockMask = dockMask ?? (fusion.Perception is not null
                    ? Reconstruct.CoastGeometry.Extract(fusion.Model, fusion.Nav, fusion.Perception, fusion.Grid.MetersPerCell).DockMask
                    : null);
                var alignment = Scanner.MapWorldRegistration.Align(
                    stitched, validMask, measuredGrid, fusion.Grid, fusion.CoastGround, fusion.Layers, ct, effectiveDockMask);
                if (alignment is null)
                {
                    Serilog.Log.Warning(
                        "On-demand map scan alignment could not match island cache {MapKey} ({Width}x{Height}) in {Dir}",
                        fusion.Snapshot.MapKey.Prefix, fusion.Grid.Width, fusion.Grid.Height, fullDir);
                    return null;
                }

                alignment = alignment with { MapKeyPrefix = fusion.Snapshot.MapKey.Prefix };
                const int rectCellPx = 32;
                var (squareBgr, squareValid, gridLineMask) = Scanner.MapChunkGridDetector.RectifyToSquareChunks(
                    stitched, alignment.Grid, cellPx: rectCellPx, validMask: validMask);
                using (squareBgr)
                using (squareValid)
                using (gridLineMask)
                {
                    string squarePath = Path.Combine(fullDir, StitchedSquareFileName);
                    string tempSquarePath = Path.Combine(fullDir, $".{StitchedSquareFileName}.{Guid.NewGuid():N}.png");
                    string tempRegPath = Path.Combine(fullDir, $".{RegistrationFileName}.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        if (!Cv2.ImEncode(".png", squareBgr, out byte[] squareBytes))
                        {
                            Serilog.Log.Warning("On-demand map scan alignment failed to encode rectified atlas for {Dir}", fullDir);
                            return null;
                        }
                        File.WriteAllBytes(tempSquarePath, squareBytes);
                        var updated = summary with { ChunkGrid = alignment.Grid, WorldAlignment = alignment };
                        File.WriteAllText(tempRegPath, JsonConvert.SerializeObject(updated, Formatting.Indented));
                        File.Move(tempSquarePath, squarePath, overwrite: true);
                        File.Move(tempRegPath, regPath, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(tempSquarePath)) try { File.Delete(tempSquarePath); } catch { }
                        if (File.Exists(tempRegPath)) try { File.Delete(tempRegPath); } catch { }
                    }
                }

                Serilog.Log.Information(
                    "Aligned pure map scan on demand for {MapKey}: mode={Mode} grid={ChunksX}x{ChunksY} iou={IoU:F3} anchorIoU={AnchorIoU:F3} cov={Cov:F3} res=({Rx},{Ry})",
                    fusion.Snapshot.MapKey.Prefix, alignment.AlignmentMode, alignment.Grid.ChunksX, alignment.Grid.ChunksY,
                    alignment.LandIoU, alignment.AnchorIoU ?? alignment.LandIoU, alignment.Coverage, alignment.ResidualX, alignment.ResidualY);
                return TryCreateWorldAligned(fullDir, snapshotDigest, spec, maxErrorCells);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "On-demand map scan alignment failed in {Dir}", directory);
                return null;
            }
        }
    }

    private static Mat? DecodeColorImage(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var mat = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (mat.Empty())
        {
            mat.Dispose();
            return null;
        }
        return mat;
    }

    private static Mat LoadOrBuildValidMask(string directory, Mat stitched)
    {
        string maskPath = Path.Combine(directory, ValidMaskFileName);
        if (File.Exists(maskPath))
        {
            var loaded = Cv2.ImDecode(File.ReadAllBytes(maskPath), ImreadModes.Grayscale);
            if (!loaded.Empty() && loaded.Width == stitched.Width && loaded.Height == stitched.Height)
                return loaded;
            loaded.Dispose();
        }

        using var gray = new Mat();
        Cv2.CvtColor(stitched, gray, ColorConversionCodes.BGR2GRAY);
        var mask = new Mat();
        Cv2.Threshold(gray, mask, 0, 255, ThresholdTypes.Binary);
        return mask;
    }

    public static IslandAtlasBinding? TryCreateWorldAligned(
        string? directory,
        string snapshotDigest,
        GridSpec spec,
        double maxErrorCells = 0.5)
    {
        if (!HasAtlasPair(directory) || string.IsNullOrWhiteSpace(snapshotDigest))
            return null;

        try
        {
            string fullDir = Path.GetFullPath(directory!);
            string regPath = Path.Combine(fullDir, RegistrationFileName);
            string imgPath = Path.Combine(fullDir, StitchedSquareFileName);
            if (!File.Exists(imgPath))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(regPath));
            if (!doc.RootElement.TryGetProperty("WorldAlignment", out var alignment) ||
                alignment.ValueKind != JsonValueKind.Object ||
                !alignment.TryGetProperty("Grid", out var grid))
                return null;

            int chunk = grid.GetProperty("ChunkSize").GetInt32();
            int chunksX = grid.GetProperty("ChunksX").GetInt32();
            int chunksY = grid.GetProperty("ChunksY").GetInt32();
            if (chunk <= 0 || spec.Width < chunk * 2 || spec.Height < chunk * 2 ||
                (long)chunksX * chunk != spec.Width || (long)chunksY * chunk != spec.Height)
            {
                Serilog.Log.Warning(
                    "World-aligned atlas dimensions {CellsX}x{CellsY} do not match cache spec {Width}x{Height} in {Dir}",
                    (long)chunksX * chunk, (long)chunksY * chunk, spec.Width, spec.Height, fullDir);
                return null;
            }

            using var image = Cv2.ImDecode(File.ReadAllBytes(imgPath), ImreadModes.Grayscale);
            if (image.Empty() || (long)image.Width * spec.Height != (long)image.Height * spec.Width)
            {
                Serilog.Log.Warning(
                    "World-aligned atlas image size {ImgW}x{ImgH} does not match cache spec {Width}x{Height} in {Dir}",
                    image.Width, image.Height, spec.Width, spec.Height, fullDir);
                return null;
            }

            double scale = (double)image.Width / spec.Width;
            double origin = .5 / scale - .5;
            AtlasPoint Survey(string id, int col, int row) => new(
                new Anchor(id, new GridPoint(col, row), 0, null, null, 0.25),
                (col - origin) * scale,
                (row - origin) * scale);

            var points = ImmutableArray.Create(
                Survey("grid-nw", chunk, chunk),
                Survey("grid-ne", spec.Width - chunk, chunk),
                Survey("grid-sw", chunk, spec.Height - chunk));

            return new IslandAtlasBinding(fullDir, snapshotDigest, points, maxErrorCells);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to load world-aligned atlas metadata from {Dir}", directory);
            return null;
        }
    }

    public static Anchor ResolveEntrance(string? atlasDirectory, GridSpec spec, bool hasTemplatePlaza)
    {
        if (!string.IsNullOrWhiteSpace(atlasDirectory))
        {
            string regPath = Path.Combine(atlasDirectory, RegistrationFileName);
            if (File.Exists(regPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(regPath));
                    if (doc.RootElement.TryGetProperty("Entrance", out var ent) &&
                        ent.TryGetProperty("Col", out var colEl) &&
                        ent.TryGetProperty("Row", out var rowEl))
                    {
                        double col = colEl.GetDouble();
                        double row = rowEl.GetDouble();
                        int layer = ent.TryGetProperty("Layer", out var lEl) ? lEl.GetInt32() : 0;
                        double camYaw = ent.TryGetProperty("CameraYawDeg", out var cEl) ? cEl.GetDouble() : 0;
                        double bodyYaw = ent.TryGetProperty("BodyYawDeg", out var bEl) ? bEl.GetDouble() : 0;
                        double err = ent.TryGetProperty("ErrorCells", out var eEl) ? eEl.GetDouble() : 0.45;
                        if (col >= 0 && col < spec.Width && row >= 0 && row < spec.Height)
                            return new Anchor("entrance", new GridPoint(col, row), layer, camYaw, bodyYaw, err);
                    }
                }
                catch { }
            }
        }

        // Use the shared template only when the reconstructed pedestal matches it.
        if (hasTemplatePlaza)
        {
            var plaza = new GridPoint(Terrain.HexiaOffsetX + Terrain.PlazaHexiaX + Terrain.PlazaWidth / 2,
                Terrain.HexiaOffsetY + Terrain.PlazaHexiaY + Terrain.PlazaHeight / 2 - 1);
            return new Anchor("entrance", plaza, 0, 0, 0, 0.45);
        }

        return new Anchor("entrance", new GridPoint(spec.Width * 0.5, spec.Height * 0.5), 0, 0, 0, 0.5);
    }

    internal Atlas Read(string snapshotDigest, GridSpec spec)
    {
        if (snapshotDigest != SnapshotDigest || Points.IsDefault || Points.Length < 3 ||
            !double.IsFinite(MaxErrorCells) || MaxErrorCells <= 0)
            throw new InvalidDataException("Missing independent registration evidence.");
        string registration = Path.Combine(Directory, RegistrationFileName);
        string square = Path.Combine(Directory, StitchedSquareFileName);
        var json = File.ReadAllBytes(registration);
        using var doc = JsonDocument.Parse(json);
        var alignment = doc.RootElement.GetProperty("WorldAlignment");
        var grid = alignment.GetProperty("Grid");
        int chunk = grid.GetProperty("ChunkSize").GetInt32();
        double score = alignment.GetProperty("Score").GetDouble();
        if (chunk <= 0 || !CheckAxis("X", spec.Width) || !CheckAxis("Y", spec.Height) ||
            Math.Abs(alignment.GetProperty("MetersPerCell").GetDouble() - spec.MetersPerCell) > 1e-6 ||
            !double.IsFinite(score) || score <= 0 || score > 3.0)
            throw new InvalidDataException("Inconsistent world alignment.");
        var bytes = File.ReadAllBytes(square);
        using var image = OpenCvSharp.Cv2.ImDecode(bytes, OpenCvSharp.ImreadModes.Grayscale);
        if (image.Empty() || (long)image.Width * spec.Height != (long)image.Height * spec.Width ||
            !File.ReadAllBytes(registration).SequenceEqual(json))
            throw new InvalidDataException("Invalid or changing atlas.");
        double scale = (double)image.Width / spec.Width;
        // Pixel centers start half a pixel inside the outer cell boundary.
        double origin = .5 / scale - .5;
        if (Points.Select(p => p.Landmark.Id).Distinct().Count() != Points.Length ||
            !Points.Skip(1).Any(a => Points.Skip(1).Any(b => NonCollinear(Points[0], a, b))))
            throw new InvalidDataException("Landmarks do not constrain orientation.");
        foreach (var p in Points)
        {
            double error = NavMath.Distance(p.PixelX / scale + origin - p.Landmark.Point.Col,
                p.PixelY / scale + origin - p.Landmark.Point.Row);
            if (!(error <= MaxErrorCells) || p.PixelX < 0 || p.PixelX >= image.Width ||
                p.PixelY < 0 || p.PixelY >= image.Height)
                throw new InvalidDataException("Atlas reprojection mismatch.");
        }
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        return new("square-" + digest, digest, scale, new(origin, origin), 0);

        bool CheckAxis(string axis, int count)
        {
            int chunks = grid.GetProperty("Chunks" + axis).GetInt32();
            var lines = grid.GetProperty(axis + "Lines").EnumerateArray().Select(e => e.GetDouble()).ToArray();
            return (long)chunks * chunk == count && grid.GetProperty("Cells" + axis).GetInt32() == count &&
                Math.Abs(alignment.GetProperty("Residual" + axis).GetDouble()) <= Math.Max(MaxErrorCells, 3.0) &&
                lines.Length == chunks + 1 && lines.All(double.IsFinite) &&
                lines.Zip(lines.Skip(1)).All(pair => pair.First < pair.Second);
        }

        static bool NonCollinear(AtlasPoint o, AtlasPoint a, AtlasPoint b) =>
            Math.Abs((a.PixelX - o.PixelX) * (b.PixelY - o.PixelY) -
                     (b.PixelX - o.PixelX) * (a.PixelY - o.PixelY)) > 1;
    }

    internal static string? TryReadAlignmentMode(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        string regPath = Path.Combine(directory, RegistrationFileName);
        if (!File.Exists(regPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(regPath));
            if (doc.RootElement.TryGetProperty("WorldAlignment", out var wa) &&
                wa.ValueKind == JsonValueKind.Object &&
                wa.TryGetProperty("AlignmentMode", out var modeEl) &&
                modeEl.ValueKind == JsonValueKind.String)
                return modeEl.GetString();
        }
        catch { }
        return null;
    }

    private static bool HasAtlasPair(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) &&
        System.IO.Directory.Exists(dir) &&
        File.Exists(Path.Combine(dir, RegistrationFileName)) &&
        (File.Exists(Path.Combine(dir, StitchedSquareFileName)) ||
         File.Exists(Path.Combine(dir, StitchedImageFileName)));
}
