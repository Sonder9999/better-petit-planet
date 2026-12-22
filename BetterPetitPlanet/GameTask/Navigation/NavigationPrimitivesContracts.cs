using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using OpenCvSharp;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Unified compass world-yaw geometry for 2.5D navigation:
/// 0 deg = North (-Row), 90 deg = East (+Col), 180 deg = South (+Row), 270 deg = West (-Col).
/// Clockwise rotation increases WorldYawDeg (matching positive mouse +dx in third-person camera).
/// </summary>
public static class NavigationMath
{
    public const double MetersPerCell = 0.6;

    public static double NormalizeDeg360(double deg)
    {
        if (!double.IsFinite(deg)) return 0.0;
        return V2.Contracts.NavMath.Wrap360(deg);
    }

    public static double WrapDeg180(double deg)
    {
        if (!double.IsFinite(deg)) return 0.0;
        return V2.Contracts.NavMath.Wrap180(deg);
    }

    /// <summary>
    /// Converts MapPlayerLocator.OrangeArrow.FacingAngleDeg (image Atan2(dy, dx), where East=0, North=-90, South=+90)
    /// into compass WorldYawDeg (North=0, East=90, South=180, West=270).
    /// </summary>
    public static double MapArrowAngleToWorldYawDeg(double mapImageAtan2Deg) =>
        NormalizeDeg360(mapImageAtan2Deg + 90.0);

    public static double DeltaCellToWorldYawDeg(double dCol, double dRow)
    {
        return double.IsFinite(dCol) && double.IsFinite(dRow)
            ? V2.Contracts.NavMath.Bearing(dCol, dRow) : 0;
    }

    public static (double DCol, double DRow) WorldYawToUnitVector(double worldYawDeg)
    {
        return V2.Contracts.NavMath.Unit(NormalizeDeg360(worldYawDeg));
    }

    /// <summary>
    /// Projects a desired world movement bearing into camera-frame (Forward, Right) axes.
    /// RelDeg == 0 means camera-forward (W), +90 means camera-right (D), 180 means backward (S), -90 means left (A).
    /// </summary>
    public static (double Forward, double Right, double RelDeg) WorldYawToCameraFrame(
        double walkWorldYawDeg,
        double cameraWorldYawDeg)
    {
        double relDeg = WrapDeg180(walkWorldYawDeg - cameraWorldYawDeg);
        double rad = relDeg * (Math.PI / 180.0);
        return (Math.Cos(rad), Math.Sin(rad), relDeg);
    }

    /// <summary>
    /// Physical compensation for Petit Planet M-map orange arrow:
    /// M-map arrow reports character body facing, not camera facing.
    /// After moving at camera-relative offset lastBodyOffsetDeg, true camera yaw = arrow_yaw - last_body_offset_deg.
    /// </summary>
    public static double ComputeTrueCameraYawDeg(double arrowWorldYawDeg, double lastBodyOffsetDeg) =>
        NormalizeDeg360(arrowWorldYawDeg - lastBodyOffsetDeg);

    public static string FormatCompassLabel(double worldYawDeg)
    {
        double d = NormalizeDeg360(worldYawDeg);
        string dir = d switch
        {
            >= 337.5 or < 22.5 => "北",
            < 67.5 => "东北",
            < 112.5 => "东",
            < 157.5 => "东南",
            < 202.5 => "南",
            < 247.5 => "西南",
            < 292.5 => "西",
            _ => "西北"
        };
        return $"{d:F1}°({dir})";
    }
}

/// <summary>
/// Persisted per-machine camera &amp; sensitivity calibration (stored under app data/navigation/nav_calibration.json).
/// </summary>
public sealed record NavCalibrationProfile
{
    public double YawPxPerDeg { get; init; } = 15.0;
    public int YawSign { get; init; } = 1;
    public int PitchLockTotalDy { get; init; } = 2600;
    public bool IsYawCalibrated { get; init; }
    public DateTime? LastCalibratedUtc { get; init; }

    public static NavCalibrationProfile Default { get; } = new();
}

public static class NavCalibrationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultFilePath =>
        Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "nav_calibration.json");

    public static NavCalibrationProfile Load(string? path = null)
    {
        string target = path ?? DefaultFilePath;
        try
        {
            if (!File.Exists(target))
                return NavCalibrationProfile.Default;

            var loaded = JsonSerializer.Deserialize<NavCalibrationProfile>(File.ReadAllText(target));
            if (loaded is null ||
                !double.IsFinite(loaded.YawPxPerDeg) ||
                loaded.YawPxPerDeg is < 0.2 or > 80.0 ||
                loaded.YawSign is not (1 or -1) ||
                loaded.PitchLockTotalDy is < 200 or > 8000)
            {
                return NavCalibrationProfile.Default;
            }
            return loaded;
        }
        catch
        {
            return NavCalibrationProfile.Default;
        }
    }

    public static void Save(NavCalibrationProfile profile, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string target = path ?? DefaultFilePath;
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string temp = target + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profile, JsonOptions));
        File.Move(temp, target, overwrite: true);
    }
}

public sealed record NavigationPose(
    double GridCol,
    double GridRow,
    double ElevationM,
    double CameraYawDeg,
    double BodyYawDeg,
    double LastBodyOffsetDeg,
    double UncertaintyCells,
    double DistanceSinceLastReprobeM,
    int ReprobeCount,
    bool IsAnchored,
    bool IsPitchLocked,
    DateTime UpdatedUtc,
    string Source,
    bool IsCacheRegistered = false,
    bool IsBearingTrimmed = false)
{
    public static NavigationPose Unanchored { get; } = new(
        GridCol: 0.0,
        GridRow: 0.0,
        ElevationM: 0.0,
        CameraYawDeg: 0.0,
        BodyYawDeg: 0.0,
        LastBodyOffsetDeg: 0.0,
        UncertaintyCells: double.PositiveInfinity,
        DistanceSinceLastReprobeM: 0.0,
        ReprobeCount: 0,
        IsAnchored: false,
        IsPitchLocked: false,
        UpdatedUtc: DateTime.UtcNow,
        Source: "unanchored");

    public GridCell NearestCell => new((int)Math.Round(GridCol), (int)Math.Round(GridRow));
}

public enum MapHeadingSource { Unavailable, OrangeArrow, RegisteredMotion, Predicted }

public sealed record MapReprobeObservation(
    bool Succeeded,
    string Message,
    double ArrowWorldYawDeg,
    double TrueCameraYawDeg,
    Point2d PlayerPixel,
    double PxPerCellX,
    double PxPerCellY,
    double? MeasuredDeltaCol,
    double? MeasuredDeltaRow,
    double PhaseCorrelationResponse,
    bool UsedChunkGridScale,
    string? SavedFramePath,
    int OwnedKeysCount,
    bool ArrowOccluded = false,
    GridCell? RegisteredCacheCell = null,
    double? RegisteredElevationM = null,
    MapHeadingSource HeadingSource = MapHeadingSource.Unavailable);

public sealed record CameraOperationResult(
    bool Succeeded,
    string Message,
    double? MeasuredYawDeg,
    double? YawErrorDeg,
    double? CalibratedPxPerDeg,
    int? CalibratedYawSign,
    string? DiagnosticDir,
    int OwnedKeysCount);

public sealed record MoveStepResult(
    bool Succeeded,
    bool Aborted,
    bool Stalled,
    string Message,
    double RequestedDistanceMeters,
    double EstimatedDistanceMeters,
    double? MeasuredDistanceCells,
    double? MeasuredBearingDeg,
    double MeanBackgroundFlowPx,
    int ReprobeCount,
    IReadOnlyList<NavigationMotionSample> MotionSamples,
    string? DiagnosticDir,
    int OwnedKeysCount,
    bool Yielded = false);

public sealed record CoastalMoveToCellResult(
    bool Reached,
    bool Aborted,
    GridCell FinalCell,
    int MapOpens,
    int Stalls,
    int NewlyPatched,
    string Note,
    int OwnedKeysCount);

public sealed record CoastalPatrolExecutionOptions
{
    public int TotalLoopStops { get; init; } = 28;
    public int MaxStopsToVisit { get; init; } = 0;
    public LabMoveMode MoveMode { get; init; } = LabMoveMode.Walk;
    public bool Clockwise { get; init; } = false;
    public string? TargetPlayerName { get; init; }
    public bool RequireStopFacing { get; init; } = true;
    public bool VerifyDryBankOnArrival { get; init; } = true;
    public int StopDwellMs { get; init; } = 450;
    public Func<bool>? ShouldYieldMove { get; init; }
    public Func<CancellationToken, Task>? OnMoveYielded { get; init; }
    public Func<CancellationToken, Task>? BeforeNonWalkActionAsync { get; init; }
    public Action? AfterNonWalkAction { get; init; }
    public Action<NavLabPreviewEvent>? OnPreview { get; init; }
}

public sealed record JumpStepResult(
    bool Succeeded,
    bool Aborted,
    bool SawJumpPrompt,
    int AttemptsUsed,
    double? ForwardProgressCells,
    string Message,
    string? DiagnosticDir,
    int OwnedKeysCount);

public sealed record MultiJumpResult(
    bool Succeeded,
    int RequestedSteps,
    int CompletedSteps,
    double TotalForwardCells,
    string Message,
    string? DiagnosticDir,
    int OwnedKeysCount);

public sealed record DetourWalkResult(
    bool Succeeded,
    bool Aborted,
    int StallsEncountered,
    int PatchedObstacleCells,
    int TotalRememberedObstacles,
    int ReplansUsed,
    string Message,
    string? RoutePreviewPath,
    string? DiagnosticDir,
    int OwnedKeysCount);

public sealed record CoastalStopTelemetry(
    int StopIndex,
    GridCell TargetCell,
    GridCell ActualCell,
    double ArrivalErrorCells,
    double TargetSeaYawDeg,
    double WaterlineMeters,
    bool Reached,
    bool Skipped,
    int MapOpens,
    int Stalls,
    double ElapsedSeconds,
    string? WorldFramePath,
    string Note);

public sealed record CoastalPatrolResult(
    bool Succeeded,
    bool Aborted,
    int PlannedTotalStops,
    int RequestedVisitStops,
    int VisitedStops,
    int SkippedStops,
    int TotalMapOpens,
    int TotalStalls,
    int NewlyPatchedObstacles,
    bool ReturnedToStart,
    string Message,
    string? RoutePreviewPath,
    string? DiagnosticDir,
    int OwnedKeysCount);

public sealed record NavLabPreviewEvent(
    string StatusText,
    Mat? FrameClone,
    IReadOnlyList<VisionOverlayBox>? OverlayBoxes);

/// <summary>
/// Per-run diagnostic directory under data/navigation/diagnostics/ for failure &amp; calibration forensics.
/// </summary>
public sealed class NavDiagnosticSession
{
    private const int MaxRetainedRuns = 15;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly bool _enabled;
    private int _frameIndex;

    public string DirectoryPath { get; }
    public bool IsEnabled => _enabled;

    private NavDiagnosticSession(string directoryPath, bool enabled)
    {
        DirectoryPath = directoryPath;
        _enabled = enabled;
    }

    public static string DiagnosticsRoot =>
        Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "diagnostics");

    public static NavDiagnosticSession Create(string tag)
    {
        if (!BetterPetitPlanet.Core.Services.DiagnosticPolicy.IsDiagnosticArtifactsEnabled)
            return new NavDiagnosticSession(string.Empty, enabled: false);

        string safeTag = string.IsNullOrWhiteSpace(tag) ? "nav" : tag.Trim().Replace(' ', '_');
        string folder = Path.Combine(DiagnosticsRoot, $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeTag}");
        Directory.CreateDirectory(folder);
        BetterPetitPlanet.Core.Services.DiagnosticPolicy.PruneOldEntries(
            DiagnosticsRoot, MaxRetainedRuns, directories: true, protectedPath: folder);
        return new NavDiagnosticSession(folder, enabled: true);
    }

    public string? SaveFrame(Mat? bgr, string label)
    {
        if (!_enabled || bgr is null || bgr.Empty()) return null;
        try
        {
            int idx = System.Threading.Interlocked.Increment(ref _frameIndex);
            string path = Path.Combine(DirectoryPath, $"{idx:00}_{label}.png");
            Cv2.ImEncode(".png", bgr, out byte[] bytes);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    public string? SaveJson(string fileName, object payload)
    {
        if (!_enabled) return null;
        try
        {
            string path = Path.Combine(DirectoryPath, fileName);
            File.WriteAllText(path, JsonSerializer.Serialize(payload, JsonOptions));
            return path;
        }
        catch
        {
            return null;
        }
    }
}
