using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

public sealed record PoseTrackingOptions
{
    public bool RequireBlueLocalNameplate { get; init; } = false;
    public bool AllowMapZoomClicks { get; init; } = true;
}

/// <summary>
/// L0 continuous pose tracker with low-frequency M-map reprobing and physical body-offset compensation:
/// true_cam_yaw = (arrow_yaw - last_body_offset_deg) mod 360.
/// Uses CN-server cream-white player nameplate localization by default (no blue-nameplate assumption)
/// and measures displacement without manual 3-point calibration via chunk-grid scale + masked phase correlation.
/// </summary>
public sealed class PoseTracker : IDisposable
{
    private const int MapToggleTimeoutMs = 4500;
    private const double MinPhaseCorrResponse = 0.14;
    private const double DefaultCellsPerScreenHeight = 72.0; // ~15 px/cell at 1080p, ~20 px/cell at 1440p

    private readonly GameProcessDetector _processDetector;
    private readonly IOcrEngine? _ocrEngine;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;
    private readonly IslandNavigationContext? _islandContext;
    private readonly MapPlayerNavigationController _mapLocatorController;
    private readonly MapUiConfig _mapUiConfig = new();
    private readonly object _gate = new();
    private readonly PoseTrackingOptions _options;
    public int TotalMapOpens { get; private set; }
    public int ZoomClicks => _mapLocatorController.ZoomClicks;
    public double TotalMapOpenSeconds { get; private set; }
    public int Step0NotFoundCount => _mapLocatorController.Step0NotFoundCount;

    public MapPlayerLocateFrameResult LocateMapPlayer(Mat frame, string? targetName = null) =>
        MapPlayerLocator.Locate(frame, targetName, _ocrEngine, applyHudMask: true,
            requireBlueLocalNameplate: _options.RequireBlueLocalNameplate, allowNameplateOnlyFallback: true);

    public static bool NeedsPrecisionZoom(double? correlation) =>
        !correlation.HasValue || !double.IsFinite(correlation.Value) || correlation.Value < 0.45;

    private NavigationPose _current = NavigationPose.Unanchored;
    private Mat? _lastMapGray;
    private CacheGridFix? _lastMotionFix;
    private bool _straightMove;
    private Point2d? _lastMapPlayerPx;
    private double _lastPxPerCellX;
    private double _lastPxPerCellY;
    private bool _hasLastMapAnchor;
    private double _lastMapAnchorCol;
    private double _lastMapAnchorRow;
    private string? _learnedPlayerName;

    public NavigationPose Current
    {
        get { lock (_gate) return _current; }
    }

    public PoseTracker(
        GameProcessDetector processDetector,
        IOcrEngine? ocrEngine,
        InputOwner inputOwner,
        ILogger logger,
        IslandNavigationContext? islandContext = null,
        PoseTrackingOptions? options = null)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _ocrEngine = ocrEngine;
        _inputOwner = inputOwner ?? throw new ArgumentNullException(nameof(inputOwner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _islandContext = islandContext;
        _options = options ?? new PoseTrackingOptions();
        _mapLocatorController = new MapPlayerNavigationController(processDetector, ocrEngine, inputOwner, logger);
    }

    public void Reset()
    {
        _mapLocatorController.ClearKnownPlate();
        lock (_gate)
        {
            _current = NavigationPose.Unanchored;
            _lastMotionFix = null;
            _straightMove = false;
            _lastMapGray?.Dispose();
            _lastMapGray = null;
            _lastMapPlayerPx = null;
            _lastPxPerCellX = 0;
            _lastPxPerCellY = 0;
            _hasLastMapAnchor = false;
            _lastMapAnchorCol = 0;
            _lastMapAnchorRow = 0;
        }
    }

    public void MarkPitchLocked(bool locked)
    {
        lock (_gate)
        {
            _current = _current with { IsPitchLocked = locked, UpdatedUtc = DateTime.UtcNow };
        }
    }

    public void AdjustElevation(double deltaElevationMeters)
    {
        if (!double.IsFinite(deltaElevationMeters)) return;
        lock (_gate)
        {
            _current = _current with
            {
                ElevationM = Math.Round(_current.ElevationM + deltaElevationMeters, 2),
                UpdatedUtc = DateTime.UtcNow
            };
        }
    }

    public void PredictAfterMove(double walkWorldYawDeg, double distanceMeters, double bodyOffsetDeg, bool straight = false)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters < 0) return;
        double distCells = distanceMeters / NavigationMath.MetersPerCell;
        var (dCol, dRow) = NavigationMath.WorldYawToUnitVector(walkWorldYawDeg);
        double normYaw = NavigationMath.NormalizeDeg360(walkWorldYawDeg);
        double normOffset = NavigationMath.WrapDeg180(bodyOffsetDeg);

        lock (_gate)
        {
            SetPredictionLocked(_current, dCol * distCells, dRow * distCells, distanceMeters, normYaw, normOffset, straight);
        }
    }

    // Replace the previous projection of this hold. A map fix, reset or another pose writer
    // supersedes it permanently, including any delayed release or stall rollback.
    internal NavigationPose? PublishHeldMove(NavigationPose origin, NavigationPose expected,
        double colMeters, double rowMeters, double meters, double bodyOffsetDeg, bool straight)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected)) return null;
            if (meters == 0)
            {
                _straightMove = false;
                return _current = origin;
            }
            SetPredictionLocked(origin, colMeters / NavigationMath.MetersPerCell, rowMeters / NavigationMath.MetersPerCell,
                meters, NavigationMath.NormalizeDeg360(origin.CameraYawDeg + bodyOffsetDeg), bodyOffsetDeg, straight);
            return _current;
        }
    }

    private void SetPredictionLocked(NavigationPose origin, double dCol, double dRow, double meters,
        double yaw, double offset, bool straight)
    {
        // Only a single completed straight hold can supply a facing measurement.
        _straightMove = straight && origin.DistanceSinceLastReprobeM == 0 && meters > 0;
        double turn = origin.IsAnchored ? NavigationMath.WrapDeg180(yaw - origin.BodyYawDeg) : 0;
        double growth = DeadReckoningKinematics.ComputeUncertaintyDeltaCells(meters, turn, origin.IsBearingTrimmed);
        _current = origin with
        {
            GridCol = origin.GridCol + dCol,
            GridRow = origin.GridRow + dRow,
            BodyYawDeg = yaw,
            LastBodyOffsetDeg = offset,
            UncertaintyCells = (double.IsFinite(origin.UncertaintyCells) ? origin.UncertaintyCells : 0.5) + growth,
            DistanceSinceLastReprobeM = origin.DistanceSinceLastReprobeM + meters,
            UpdatedUtc = DateTime.UtcNow,
            Source = "dead_reckoning"
        };
    }

    public void PredictAfterCameraTurn(double deltaYawDeg)
    {
        if (!double.IsFinite(deltaYawDeg)) return;
        lock (_gate)
        {
            double nextCam = NavigationMath.NormalizeDeg360(_current.CameraYawDeg + deltaYawDeg);
            // Standing camera rotation does NOT turn the character's physical body; update offset accordingly.
            double nextOffset = NavigationMath.WrapDeg180(_current.BodyYawDeg - nextCam);
            _current = _current with
            {
                CameraYawDeg = nextCam,
                LastBodyOffsetDeg = nextOffset,
                IsBearingTrimmed = false,
                UpdatedUtc = DateTime.UtcNow,
                Source = "camera_turn"
            };
        }
    }

    public void PredictAfterFaceTurn(double exactKeyOffsetDeg)
    {
        double normOffset = NavigationMath.WrapDeg180(exactKeyOffsetDeg);
        lock (_gate)
        {
            _straightMove = false;
            double bodyYaw = NavigationMath.NormalizeDeg360(_current.CameraYawDeg + normOffset);
            _current = _current with
            {
                BodyYawDeg = bodyYaw,
                LastBodyOffsetDeg = normOffset,
                UpdatedUtc = DateTime.UtcNow,
                Source = "face_pulse"
            };
        }
    }

    public void ApplyMeasuredBearingCorrection(double bearingErrorDeg, double maxStepDeg = 15.0)
    {
        if (!double.IsFinite(bearingErrorDeg)) return;
        double clamped = Math.Clamp(NavigationMath.WrapDeg180(bearingErrorDeg), -maxStepDeg, maxStepDeg);
        lock (_gate)
        {
            if (!_current.IsAnchored) return;
            double nextCam = NavigationMath.NormalizeDeg360(_current.CameraYawDeg + clamped);
            double nextOffset = NavigationMath.WrapDeg180(_current.BodyYawDeg - nextCam);
            _current = _current with
            {
                CameraYawDeg = nextCam,
                LastBodyOffsetDeg = nextOffset,
                IsBearingTrimmed = true,
                UpdatedUtc = DateTime.UtcNow,
                Source = "bearing_correction"
            };
        }
    }

    public void ConfirmBearingTrimmed()
    {
        lock (_gate)
        {
            if (!_current.IsAnchored) return;
            _current = _current with
            {
                IsBearingTrimmed = true,
                UpdatedUtc = DateTime.UtcNow
            };
        }
    }

    /// <summary>
    /// Unclamped camera-yaw recalibration from ground-truth M-map displacement (LAN Finding #4:
    /// decouples walking basis from noisy/stale orange arrow estimates when the user rotated the camera).
    /// </summary>
    public double RecalibrateCameraYawFromMeasuredBearing(double commandedWorldYawDeg, double measuredBearingDeg)
    {
        double err = NavigationMath.WrapDeg180(measuredBearingDeg - commandedWorldYawDeg);
        if (!double.IsFinite(err)) return 0.0;
        lock (_gate)
        {
            double nextCam = NavigationMath.NormalizeDeg360(_current.CameraYawDeg + err);
            double nextOffset = NavigationMath.WrapDeg180(_current.BodyYawDeg - nextCam);
            _current = _current with
            {
                CameraYawDeg = nextCam,
                LastBodyOffsetDeg = nextOffset,
                IsBearingTrimmed = true,
                UpdatedUtc = DateTime.UtcNow,
                Source = "displacement_basis_recal"
            };
        }
        return err;
    }

    public bool IsPoseFresh(TimeSpan maxAge)
    {
        var p = Current;
        return p.IsAnchored && (DateTime.UtcNow - p.UpdatedUtc) <= maxAge;
    }

    public bool ShouldReprobe(
        double distanceThresholdM = 8.0,
        double maxUncertaintyCells = 1.5,
        bool approachingGoal = false)
    {
        var p = Current;
        if (!p.IsAnchored) return true;
        if (approachingGoal && p.DistanceSinceLastReprobeM >= 1.2) return true;
        return p.DistanceSinceLastReprobeM >= distanceThresholdM || p.UncertaintyCells >= maxUncertaintyCells;
    }

    public NavigationPose ApplyMapReprobe(
        double? mapArrowImageAngleDeg,
        double? deltaCol = null,
        double? deltaRow = null,
        double? absoluteCol = null,
        double? absoluteRow = null,
        double? elevationM = null,
        bool assumeZeroBodyOffset = false,
        bool preserveCameraYaw = false,
        bool isArrowBlurred = false,
        bool isCacheRegistered = false,
        double uncertaintyCells = 0.35,
        string source = "m_map_reprobe",
        double? measuredBodyYaw = null)
    {
        double? arrowWorldYaw = mapArrowImageAngleDeg.HasValue
            ? NavigationMath.MapArrowAngleToWorldYawDeg(mapArrowImageAngleDeg.Value)
            : measuredBodyYaw is double yaw && double.IsFinite(yaw) ? NavigationMath.NormalizeDeg360(yaw) : null;
        lock (_gate)
        {
            double trueCamYaw;
            double bodyYaw;
            double bodyOffset;
            if (!arrowWorldYaw.HasValue)
            {
                // Nameplate-only fallback (arrow occluded by cliff edge/roof): preserve trusted camera & body basis!
                trueCamYaw = _current.CameraYawDeg;
                bodyYaw = _current.BodyYawDeg;
                bodyOffset = _current.LastBodyOffsetDeg;
            }
            else if (preserveCameraYaw && _current.IsAnchored)
            {
                // Preserve known camera yaw after a modulated/detour walk (decouples walking basis from arrow noise).
                trueCamYaw = _current.CameraYawDeg;
                bodyYaw = arrowWorldYaw.Value;
                bodyOffset = NavigationMath.WrapDeg180(bodyYaw - trueCamYaw);
            }
            else
            {
                bodyYaw = arrowWorldYaw.Value;
                bodyOffset = (assumeZeroBodyOffset || !_current.IsAnchored) ? 0.0 : _current.LastBodyOffsetDeg;
                double candidateCam = NavigationMath.ComputeTrueCameraYawDeg(bodyYaw, bodyOffset);

                // LAN Finding #4 outlier guard: blurred edge arrows can jump up to 100 deg on a single frame.
                // If already anchored and not doing a fresh W-alignment, reject >35 deg single-frame blurred outliers.
                if (isArrowBlurred && !assumeZeroBodyOffset && _current.IsAnchored &&
                    Math.Abs(NavigationMath.WrapDeg180(candidateCam - _current.CameraYawDeg)) > 35.0)
                {
                    trueCamYaw = _current.CameraYawDeg;
                    bodyOffset = NavigationMath.WrapDeg180(bodyYaw - trueCamYaw);
                }
                else
                {
                    trueCamYaw = candidateCam;
                }
            }

            // Anchor displacement relative to the previous M-map frame (NOT _current dead-reckoning)
            // so dead-reckoned motion and wall-slide drift are never double-counted with M-map phase correlation.
            double nextCol = absoluteCol ?? (deltaCol.HasValue && _hasLastMapAnchor
                ? _lastMapAnchorCol + deltaCol.Value
                : _current.GridCol);
            double nextRow = absoluteRow ?? (deltaRow.HasValue && _hasLastMapAnchor
                ? _lastMapAnchorRow + deltaRow.Value
                : _current.GridRow);

            _lastMapAnchorCol = nextCol;
            _lastMapAnchorRow = nextRow;
            _hasLastMapAnchor = true;
            _straightMove = false;

            _current = _current with
            {
                GridCol = nextCol,
                GridRow = nextRow,
                ElevationM = elevationM ?? _current.ElevationM,
                CameraYawDeg = trueCamYaw,
                BodyYawDeg = bodyYaw,
                LastBodyOffsetDeg = bodyOffset,
                UncertaintyCells = uncertaintyCells,
                DistanceSinceLastReprobeM = 0.0,
                ReprobeCount = _current.ReprobeCount + 1,
                IsAnchored = arrowWorldYaw.HasValue || (_current.IsAnchored && !assumeZeroBodyOffset),
                IsCacheRegistered = isCacheRegistered || _current.IsCacheRegistered,
                UpdatedUtc = DateTime.UtcNow,
                Source = source
            };
            return _current;
        }
    }

    /// <summary>
    /// Low-frequency M-map reprobe:
    /// opens M-map, locates player arrow (CN white nameplate default), measures map-pixel displacement via
    /// chunk grid + masked phase correlation, updates true_cam_yaw = arrow_yaw - last_body_offset_deg,
    /// and closes M-map back to the 3D world HUD.
    /// </summary>
    public async Task<MapReprobeObservation> ReprobeViaMapAsync(
        string? targetPlayerName = null,
        bool assumeZeroBodyOffset = false,
        bool preserveCameraYaw = false,
        bool closeMapAfter = true,
        NavDiagnosticSession? diagnostics = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default,
        bool centerPlayerForElevation = false)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口。");

        if (!EnsureGameForeground(ct))
            return Fail("无法将《星布谷地》切换至前台或已触发急停。");

        bool straight;
        lock (_gate)
        {
            straight = _straightMove;
            _straightMove = false;
        }
        bool openedByUs = false;
        bool alreadyOpen = false;
        bool closedMap = false;
        var mapTimer = new Stopwatch();
        var locateTimer = new Stopwatch();
        var stageTimer = new Stopwatch();
        var reprobeTimer = Stopwatch.StartNew();
        double entryCaptureSeconds = 0, keyPressSeconds = 0, openWaitSeconds = 0;
        double registrationSeconds = 0, anchorSeconds = 0, edgePanSeconds = 0, closeSeconds = 0;
        int panSteps = 0;
        try
        {
            stageTimer.Restart();
            using var entryFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            entryCaptureSeconds = stageTimer.Elapsed.TotalSeconds;
            if (entryFrame is null || entryFrame.Empty())
                return Fail("无法捕获游戏画面。");

            alreadyOpen = MapUiInspector.InspectMapUi(entryFrame, _mapUiConfig).IsMapScreen;
            if (!alreadyOpen)
            {
                onPreview?.Invoke(new NavLabPreviewEvent("正在打开 M 大地图重锚位姿...", null, null));
                stageTimer.Restart();
                if (!AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, "M", holdMs: 45))
                    return Fail("无法发送 M 键打开大地图（游戏可能不在前台）。");
                keyPressSeconds = stageTimer.Elapsed.TotalSeconds;
                openedByUs = true;
                TotalMapOpens++;
                mapTimer.Start();
                stageTimer.Restart();

                bool mapReady;
                try { mapReady = await WaitForMapStateAsync(hwnd, expectMapOpen: true, ct).ConfigureAwait(false); }
                finally { openWaitSeconds = stageTimer.Elapsed.TotalSeconds; }
                if (!mapReady)
                {
                    using var stuckFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
                    string? failPath = diagnostics?.SaveFrame(stuckFrame, "map_open_timeout");
                    return Fail("等待 M 大地图打开超时。", failPath);
                }
                _logger.LogInformation("[PoseTracker] OpenWaitSeconds={Seconds:F3}", openWaitSeconds);
            }

            // Delegate locating on the open M-map to MapPlayerNavigationController (single source of truth):
            // handles crisp InView fast-path, OffScreen white-arrow diagonal tracking, bottom-left 友邻/设施/房屋
            // HUD unhide (S -> A -> W), and boundary-stall-aware 2D serpentine sweep across the whole island.
            MapPlayerLocateFrameResult? bestLocate = null;
            Mat? bestFrame = null;
            string? effectiveTargetName = !string.IsNullOrWhiteSpace(targetPlayerName)
                ? targetPlayerName.Trim()
                : Volatile.Read(ref _learnedPlayerName);
            try
            {
                locateTimer.Start();
                var prediction = Current;
                GridCell? predictedCell = prediction.IsCacheRegistered && prediction.DistanceSinceLastReprobeM < 22.0
                    ? prediction.NearestCell
                    : null;
                var (sweepPrimary, sweepSecondary) = PredictEdgeSweepKeys();
                Point2d? offset = null;
                if (openedByUs && predictedCell.HasValue && _islandContext?.Map?.Topology.Scope.Grid is { } grid)
                {
                    var origin = grid.WorldPosition(0, 0);
                    offset = new Point2d(prediction.GridCol - origin.Col, prediction.GridRow - origin.Row);
                }
                var (locSummary, locatedFrame, locatedRes) = _mapLocatorController.LocateOnOpenMap(
                    hwnd,
                    targetName: effectiveTargetName,
                    allowNameplateOnlyFallback: true,
                    fastAcceptSafeInterior: !centerPlayerForElevation,
                    onProgress: null,
                    ct: ct,
                    requireBlueLocalNameplate: _options.RequireBlueLocalNameplate,
                    allowOccludedFastAccept: Current.IsAnchored,
                    preferredSweepKey: sweepPrimary,
                    secondarySweepKey: sweepSecondary,
                    maximizeZoom: _options.AllowMapZoomClicks,
                    predictedOffsetCells: offset);
                locateTimer.Stop();
                panSteps = locSummary.PanSteps;
                _logger.LogInformation("[PoseTracker] LocateSeconds={Seconds:F3} PanSteps={Pans}", locateTimer.Elapsed.TotalSeconds, locSummary.PanSteps);
                bestFrame = locatedFrame;
                bestLocate = locatedRes;

                if (!locSummary.Succeeded || bestFrame is null || bestLocate?.Primary is not { State: MapPlayerLocateState.InView } primary ||
                    (primary.OrangeArrow is null && primary.NameplateBBox is null))
                {
                    if (string.IsNullOrWhiteSpace(targetPlayerName) && !string.IsNullOrWhiteSpace(effectiveTargetName))
                    {
                        _logger.LogWarning("[PoseTracker] 已清除可能误学的玩家名牌缓存 \"{Name}\"，下次重锚将重新识别。", effectiveTargetName);
                        Volatile.Write(ref _learnedPlayerName, null);
                    }
                    string? failPath = diagnostics?.SaveFrame(bestFrame, "reprobe_no_arrow");
                    return Fail($"M 大地图未识别到角色位置（状态={bestLocate?.State}，{locSummary.Message}）。", failPath);
                }

                // Auto-learn the confirmed local player nameplate ONLY on an unambiguous single-detection frame
                // with a crisp high-confidence orange arrow so an adjacent NPC villager on CN white-nameplate
                // clients is never mis-learned as the local player.
                if (string.IsNullOrWhiteSpace(targetPlayerName) && ShouldAutoLearnPlayerName(bestLocate, primary))
                {
                    Volatile.Write(ref _learnedPlayerName, primary.NameText!.Trim());
                    effectiveTargetName = primary.NameText!.Trim();
                }

                var exclusions = MapPlayerLocator.GetViewportExclusions(bestLocate);
                var registrationTimer = Stopwatch.StartNew();
                CacheGridFix? cacheFix = _islandContext?.TryLocalizeOnGrid(bestFrame, primary.PlayerPos, exclusions, predictedCell);
                registrationSeconds += registrationTimer.Elapsed.TotalSeconds;
                _logger.LogInformation("[PoseTracker] RegistrationSeconds={Seconds:F3} Correlation={Correlation:F3}",
                    registrationTimer.Elapsed.TotalSeconds, cacheFix?.Correlation);

                bool arrowOccluded = primary.OrangeArrow is null;
                string? savedPath = diagnostics?.SaveFrame(bestFrame, arrowOccluded ? "reprobe_map_nameplate" : "reprobe_map");
                var boxes = MapPlayerLocator.BuildOverlayBoxes(bestLocate);

                // Estimate pixels/cell from cache atlas match, else region-load chunk grid, else resolution-scaled fallback.
                bool regionLoadOn = MapUiInspector.InspectMapUi(bestFrame, _mapUiConfig).RegionLoadEnabled;
                var (pxPerCellX, pxPerCellY, usedGrid) = cacheFix is not null
                    ? (cacheFix.PxPerCellX, cacheFix.PxPerCellY, true)
                    : EstimatePixelsPerCell(bestFrame, regionLoadOn);

                double? arrowImgAngle = primary.OrangeArrow?.FacingAngleDeg;
                double? motionYaw, measuredDCol, measuredDRow;
                double corrResp;
                NavigationPose beforeFix, updatedPose;
                // Keep the reference frame, measured delta and pose in the same anchor epoch.
                lock (_gate)
                {
                    beforeFix = _current;
                    stageTimer.Restart();
                    double? phaseDCol = null, phaseDRow = null;
                    corrResp = 0;
                    motionYaw = null;
                    if (cacheFix is not null)
                    {
                        motionYaw = RefreshMapAnchorFrame(bestFrame, bestLocate, primary.PlayerPos, pxPerCellX, pxPerCellY,
                            cacheFix, straight && arrowOccluded);
                        if (motionYaw.HasValue && beforeFix.IsAnchored && !assumeZeroBodyOffset &&
                            Math.Abs(NavigationMath.WrapDeg180(motionYaw.Value - beforeFix.BodyYawDeg)) > 30)
                            motionYaw = null; // Sliding along a wall cannot verify body orientation.
                    }
                    else
                        (phaseDCol, phaseDRow, corrResp) = MeasureDisplacementFromPreviousMap(
                            bestFrame, bestLocate, primary.PlayerPos, pxPerCellX, pxPerCellY);
                    measuredDCol = cacheFix is not null && _hasLastMapAnchor && beforeFix.IsCacheRegistered
                        ? cacheFix.Col - _lastMapAnchorCol
                        : phaseDCol;
                    measuredDRow = cacheFix is not null && _hasLastMapAnchor && beforeFix.IsCacheRegistered
                        ? cacheFix.Row - _lastMapAnchorRow
                        : phaseDRow;

                    updatedPose = ApplyMapReprobe(
                        mapArrowImageAngleDeg: arrowImgAngle,
                        deltaCol: phaseDCol,
                        deltaRow: phaseDRow,
                        absoluteCol: cacheFix?.Col,
                        absoluteRow: cacheFix?.Row,
                        elevationM: cacheFix?.ElevationM,
                        assumeZeroBodyOffset: assumeZeroBodyOffset,
                        preserveCameraYaw: preserveCameraYaw || (arrowOccluded && !assumeZeroBodyOffset),
                        measuredBodyYaw: motionYaw,
                        isArrowBlurred: primary.OrangeArrow?.IsBlurred ?? false,
                        isCacheRegistered: cacheFix is not null,
                        uncertaintyCells: cacheFix is not null ? 0.35 : (arrowOccluded ? 0.65 : 0.40),
                        source: motionYaw.HasValue ? "cache_avatar_motion" : cacheFix is not null
                            ? (arrowOccluded ? "cache_nameplate_reprobe" : "cache_map_reprobe")
                            : (arrowOccluded ? "nameplate_reprobe" : "m_map_reprobe"));
                }
                anchorSeconds = stageTimer.Elapsed.TotalSeconds;
                _logger.LogInformation("[PoseTracker] PhaseSeconds={Seconds:F3}", anchorSeconds);
                if (beforeFix.DistanceSinceLastReprobeM > 0 && measuredDCol.HasValue && measuredDRow.HasValue)
                {
                    double dc = updatedPose.GridCol - beforeFix.GridCol;
                    double dr = updatedPose.GridRow - beforeFix.GridRow;
                    _logger.LogInformation("[PoseTracker] PoseDrift Source={Source} WalkM={WalkM:F2} DCol={DCol:F2} DRow={DRow:F2} DriftM={DriftM:F2} Corr={Corr:F2}",
                        updatedPose.Source, beforeFix.DistanceSinceLastReprobeM, dc, dr,
                        double.Hypot(dc, dr) * NavigationMath.MetersPerCell, cacheFix?.Correlation ?? corrResp);
                }

                double arrowWorldYaw = arrowImgAngle.HasValue
                    ? NavigationMath.MapArrowAngleToWorldYawDeg(arrowImgAngle.Value)
                    : updatedPose.BodyYawDeg;

                static double CleanZero(double v) => Math.Abs(v) < 0.05 ? 0.0 : v;
                string deltaNote = measuredDCol.HasValue && measuredDRow.HasValue
                    ? $" · 位移({CleanZero(measuredDCol.Value):+0.0;-0.0;0.0}, {CleanZero(measuredDRow.Value):+0.0;-0.0;0.0})格"
                    : "";
                string cacheNote = cacheFix is not null
                    ? $" · 缓存({cacheFix.NearestCell.Col},{cacheFix.NearestCell.Row} L{cacheFix.Layer} {cacheFix.ElevationM:F1}m corr={cacheFix.Correlation:F2})"
                    : $" (corr={corrResp:F2})";
                string arrowNote = !updatedPose.IsAnchored ? "仅定位名牌，朝向待确认" : motionYaw.HasValue
                    ? $"名牌位移实测 {NavigationMath.FormatCompassLabel(motionYaw.Value)}"
                    : arrowOccluded
                    ? "名牌保底(箭头遮挡，沿用推算朝向)"
                    : $"箭头 {NavigationMath.FormatCompassLabel(arrowWorldYaw)}";
                string msg =
                    $"M图重锚成功：{arrowNote} -> " +
                    $"镜头 {NavigationMath.FormatCompassLabel(updatedPose.CameraYawDeg)} " +
                    $"(体偏 {updatedPose.LastBodyOffsetDeg:+0.0;-0.0}°){deltaNote}{cacheNote}";

                _logger.LogInformation(
                    "[PoseTracker] {Message} | Px=({X:F1},{Y:F1}) Scale=({Sx:F2},{Sy:F2}) Cache={HasCache}",
                    msg, primary.PlayerPos.X, primary.PlayerPos.Y, pxPerCellX, pxPerCellY, cacheFix is not null);

                onPreview?.Invoke(new NavLabPreviewEvent(msg, bestFrame.Clone(), boxes));

                // Proactively recenter M-map viewport only when cache registration failed (falling back to phase correlation)
                // and LocateOnOpenMap has not already hit the map scroll boundary.
                var edgePanKeys = locSummary.ReachedBoundary || cacheFix is not null || !NeedsPrecisionZoom(cacheFix?.Correlation)
                    ? []
                    : GetEdgeRecenterPanKeys(primary.PlayerPos, bestFrame.Width, bestFrame.Height);
                if (edgePanKeys.Count > 0)
                {
                    stageTimer.Restart();
                    int edgeHoldMs = Math.Clamp((int)Math.Round(3600.0 / Math.Max(16.0, pxPerCellX)), 95, 180);
                    _logger.LogInformation(
                        "[PoseTracker] 角色贴近 M 图边缘 Px=({X:F0},{Y:F0})，平移 ({Keys} {Ms}ms) 预居中大地图以便下次重锚。",
                        primary.PlayerPos.X, primary.PlayerPos.Y, string.Join("+", edgePanKeys), edgeHoldMs);
                    await PanOpenMapAsync(edgePanKeys, holdMs: edgeHoldMs, ct).ConfigureAwait(false);
                    using var recenteredFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
                    if (recenteredFrame is not null && !recenteredFrame.Empty())
                    {
                        var recenterLoc = LocateMapPlayer(recenteredFrame, effectiveTargetName);
                        if (recenterLoc.Primary is { State: MapPlayerLocateState.InView } recPrimary &&
                            (recPrimary.OrangeArrow is not null || recPrimary.NameplateBBox is not null))
                        {
                            RefreshMapAnchorFrame(recenteredFrame, recenterLoc, recPrimary.PlayerPos, pxPerCellX, pxPerCellY, cacheFix);
                        }
                    }
                    edgePanSeconds = stageTimer.Elapsed.TotalSeconds;
                }

                if (closeMapAfter && (openedByUs || alreadyOpen))
                {
                    stageTimer.Restart();
                    await CloseMapBackToWorldAsync(hwnd, ct).ConfigureAwait(false);
                    closeSeconds = stageTimer.Elapsed.TotalSeconds;
                    _logger.LogInformation("[PoseTracker] CloseSeconds={Seconds:F3}", stageTimer.Elapsed.TotalSeconds);
                    closedMap = true;
                }

                return new MapReprobeObservation(
                    Succeeded: updatedPose.IsAnchored,
                    Message: msg,
                    ArrowWorldYawDeg: arrowWorldYaw,
                    TrueCameraYawDeg: updatedPose.CameraYawDeg,
                    PlayerPixel: primary.PlayerPos,
                    PxPerCellX: pxPerCellX,
                    PxPerCellY: pxPerCellY,
                    MeasuredDeltaCol: measuredDCol,
                    MeasuredDeltaRow: measuredDRow,
                    PhaseCorrelationResponse: cacheFix?.Correlation ?? corrResp,
                    UsedChunkGridScale: usedGrid,
                    SavedFramePath: savedPath,
                    OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count,
                    ArrowOccluded: arrowOccluded,
                    RegisteredCacheCell: cacheFix?.NearestCell,
                    RegisteredElevationM: cacheFix?.ElevationM,
                    HeadingSource: !arrowOccluded ? MapHeadingSource.OrangeArrow :
                        motionYaw.HasValue ? MapHeadingSource.RegisteredMotion :
                        updatedPose.IsAnchored ? MapHeadingSource.Predicted : MapHeadingSource.Unavailable);
            }
            finally
            {
                bestFrame?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            return Fail("M 图重锚已取消或触发 F12 急停。");
        }
        finally
        {
            // Guarantee M-map is closed back to 3D world on ALL exit paths (including NotFound / roof occlusion / timeout / cancel)
            // so subsequent WASD movement never accidentally pans the M-map overlay.
            if (closeMapAfter && (openedByUs || alreadyOpen) && !closedMap)
            {
                try
                {
                    stageTimer.Restart();
                    if (!ct.IsCancellationRequested && !AutomationFrameHelper.IsF12Pressed() && _processDetector.IsGameForeground())
                        await CloseMapBackToWorldAsync(hwnd, ct).ConfigureAwait(false);
                    else
                        TryCloseMapBestEffort(hwnd);
                    closeSeconds += stageTimer.Elapsed.TotalSeconds;
                }
                catch
                {
                    TryCloseMapBestEffort(hwnd);
                }
            }
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            // Includes entry capture and key hold, which the legacy MapOpenSeconds
            // counter excludes. Residual includes image encoding, overlays and bookkeeping.
            double wallSeconds = reprobeTimer.Elapsed.TotalSeconds;
            double locateSeconds = locateTimer.Elapsed.TotalSeconds;
            double residualSeconds = Math.Max(0, wallSeconds - entryCaptureSeconds - keyPressSeconds -
                openWaitSeconds - locateSeconds - registrationSeconds - anchorSeconds - edgePanSeconds - closeSeconds);
            _logger.LogInformation("[PoseTracker] ReprobeTiming WallSeconds={Wall:F3} EntryCaptureSeconds={Capture:F3} KeyPressSeconds={Key:F3} OpenWaitSeconds={Open:F3} LocateSeconds={Locate:F3} RegistrationSeconds={Registration:F3} AnchorSeconds={Anchor:F3} EdgePanSeconds={Edge:F3} CloseSeconds={Close:F3} ResidualSeconds={Residual:F3} PanSteps={Pans} OpenedByUs={Opened} ClosedMap={Closed}",
                wallSeconds, entryCaptureSeconds, keyPressSeconds, openWaitSeconds, locateSeconds, registrationSeconds,
                anchorSeconds, edgePanSeconds, closeSeconds, residualSeconds, panSteps, openedByUs, closedMap);
            if (mapTimer.IsRunning)
            {
                mapTimer.Stop();
                TotalMapOpenSeconds += mapTimer.Elapsed.TotalSeconds;
                _logger.LogInformation("[PoseTracker] MapOpenSeconds={Seconds:F3} TotalMapOpens={Opens} ZoomClicks={ZoomClicks} Step0NotFoundCount={Misses}",
                    mapTimer.Elapsed.TotalSeconds, TotalMapOpens, ZoomClicks, Step0NotFoundCount);
            }
        }
    }

    /// <summary>Patrol start only. A stationary label alone gives no absolute heading.
    /// Permit one bounded forward baseline only with clearance in every possible direction.</summary>
    internal async Task<MapReprobeObservation> AnchorPatrolAsync(bool alignForward, string? targetPlayerName,
        NavDiagnosticSession diagnostics, CancellationToken ct)
    {
        var first = await ReprobeViaMapAsync(targetPlayerName, assumeZeroBodyOffset: alignForward,
            diagnostics: diagnostics, ct: ct, centerPlayerForElevation: alignForward && !Current.IsAnchored).ConfigureAwait(false);
        if (first.Succeeded || !first.ArrowOccluded || !alignForward) return first;
        return await RunArrowFreeHeadingProbeAsync(first, targetPlayerName, diagnostics, ct).ConfigureAwait(false);
    }

    internal async Task<MapReprobeObservation> RunArrowFreeHeadingProbeAsync(MapReprobeObservation first,
        string? targetPlayerName, NavDiagnosticSession diagnostics, CancellationToken ct)
    {
        if (first.RegisteredCacheCell is not { } start || !(first.PhaseCorrelationResponse >= .30) ||
            _islandContext?.Map is not { Perception: { } perception } map)
            return Fail("Heading probe requires a registered starting position.", first.SavedFramePath);

        var blocked = _islandContext.DynamicObstacles?.GetBlockedCells(map.Topology);
        for (int y = -4; y <= 4; y++)
        for (int x = -4; x <= 4; x++)
        {
            if (x * x + y * y > 16) continue;
            var cell = new GridCell(start.Col + x, start.Row + y);
            if (map.Topology.GetCell(cell) is not { } node || !(Math.Abs(node.HeightMeters - Current.ElevationM) < .15) ||
                perception.InlandWater[cell.Row, cell.Col] || perception.HardColliders[cell.Row, cell.Col] ||
                map.Coast?.DockMask.Contains(cell) == true || blocked?.Contains(cell) == true)
                return Fail("No safe clearance for an arrow-free heading probe.", first.SavedFramePath);
        }

        await Task.Delay(500, ct).ConfigureAwait(false);
        var hwnd = _processDetector.FindMainWindowHandle();
        CheckAbort(ct);
        if (hwnd == IntPtr.Zero || !_processDetector.IsGameForeground()) return Fail("Heading probe lost foreground.");
        using (var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
        {
            if (frame is null || frame.Empty() || FeasibilityEvidence.HasLoadingSpinner(frame) ||
                FeasibilityEvidence.HasBlockingDialog(frame) || MapUiInspector.InspectMapUi(frame, _mapUiConfig).IsMapScreen ||
                SceneStateDetector.Detect(frame, new()).State != GameSceneState.WorldPlayable)
                return Fail("World not ready for heading probe.");
        }
        CheckAbort(ct);
        if (!_processDetector.IsGameForeground() || !AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "W"))
            return Fail("Heading probe interrupted.");
        try
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 480)
            {
                CheckAbort(ct);
                if (!_processDetector.IsGameForeground()) return Fail("Heading probe lost foreground.");
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
        }
        finally { AutomationInputHelper.KeyUpSafe(_inputOwner, "W"); }
        await Task.Delay(450, ct).ConfigureAwait(false);
        CheckAbort(ct);
        if (!_processDetector.IsGameForeground()) return Fail("Heading probe lost foreground.");
        lock (_gate) _straightMove = true;
        var second = await ReprobeViaMapAsync(targetPlayerName, assumeZeroBodyOffset: true,
            diagnostics: diagnostics, ct: ct).ConfigureAwait(false);
        if (!second.Succeeded || second.RegisteredCacheCell is null ||
            second.HeadingSource is not (MapHeadingSource.OrangeArrow or MapHeadingSource.RegisteredMotion))
            return Fail("No verified heading after forward probe.", second.SavedFramePath);
        return second;
    }

    /// <summary>
    /// Verifies the game is currently in the 3D world (not on the M-map overlay).
    /// If the M-map is open, closes it cleanly before any WASD movement input is sent.
    /// </summary>
    public async Task<bool> EnsureWorldScreenAsync(IntPtr hwnd, CancellationToken ct = default)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        CheckAbort(ct);

        using var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
        if (frame is null || frame.Empty())
            return true;

        if (!MapUiInspector.InspectMapUi(frame, _mapUiConfig).IsMapScreen)
            return true;

        _logger.LogInformation("[PoseTracker] 检测到当前仍处于 M 大地图界面，先自动关闭回到 3D 世界。");
        await CloseMapBackToWorldAsync(hwnd, ct).ConfigureAwait(false);

        using var verify = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
        return verify is null || verify.Empty() || !MapUiInspector.InspectMapUi(verify, _mapUiConfig).IsMapScreen;
    }

    private (double PxPerCellX, double PxPerCellY, bool UsedGrid) EstimatePixelsPerCell(Mat mapFrame, bool regionLoadEnabled)
    {
        if (regionLoadEnabled)
        {
            try
            {
                double pMin = Math.Max(140.0, mapFrame.Height * 0.14);
                double pMax = Math.Max(pMin + 60.0, mapFrame.Height * 0.48);
                var grid = MapChunkGridDetector.DetectChunkGrid(mapFrame, pMin, pMax);
                if (grid is not null && grid.ChunkWidthPx > 0 && grid.ChunkHeightPx > 0)
                {
                    double sx = grid.ChunkWidthPx / grid.ChunkSize;
                    double sy = grid.ChunkHeightPx / grid.ChunkSize;
                    if (sx is >= 6.0 and <= 48.0 && sy is >= 6.0 and <= 48.0)
                        return (sx, sy, true);
                }
            }
            catch
            {
                // Fall back cleanly to resolution-scaled cell pitch when region-load grid is disabled.
            }
        }

        double fallback = mapFrame.Height / DefaultCellsPerScreenHeight;
        return (fallback, fallback, false);
    }

    private (double? DeltaCol, double? DeltaRow, double Response) MeasureDisplacementFromPreviousMap(
        Mat currentFrame,
        MapPlayerLocateFrameResult locateResult,
        Point2d currentPlayerPx,
        double pxPerCellX,
        double pxPerCellY)
    {
        using var currentGray = BuildMaskedMapGray(currentFrame, locateResult);
        double? dCol = null;
        double? dRow = null;
        double response = 0.0;

        lock (_gate)
        {
            if (_lastMapGray is not null &&
                _lastMapPlayerPx is { } prevPlayerPx &&
                _lastMapGray.Size() == currentGray.Size())
            {
                using var prevFloat = new Mat();
                using var currFloat = new Mat();
                _lastMapGray.ConvertTo(prevFloat, MatType.CV_32FC1);
                currentGray.ConvertTo(currFloat, MatType.CV_32FC1);

                using var hanning = new Mat();
                Cv2.CreateHanningWindow(hanning, prevFloat.Size(), MatType.CV_32FC1);
                Point2d shift = Cv2.PhaseCorrelate(prevFloat, currFloat, hanning, out response);

                // PhaseCorrelate(prev, curr) returns how much features moved from prev -> curr:
                // curr(x, y) ~= prev(x - shift.X, y - shift.Y).
                // Therefore the player's true displacement in map pixels is (currPlayer - prevPlayer) - shift.
                if (response >= MinPhaseCorrResponse &&
                    double.IsFinite(shift.X) && double.IsFinite(shift.Y) &&
                    Math.Abs(shift.X) < currentFrame.Width * 0.40 &&
                    Math.Abs(shift.Y) < currentFrame.Height * 0.40)
                {
                    double trueDxPx = (currentPlayerPx.X - prevPlayerPx.X) - shift.X;
                    double trueDyPx = (currentPlayerPx.Y - prevPlayerPx.Y) - shift.Y;
                    double scaleX = _lastPxPerCellX > 0 ? 0.5 * (_lastPxPerCellX + pxPerCellX) : pxPerCellX;
                    double scaleY = _lastPxPerCellY > 0 ? 0.5 * (_lastPxPerCellY + pxPerCellY) : pxPerCellY;
                    dCol = trueDxPx / Math.Max(scaleX, 1.0);
                    dRow = trueDyPx / Math.Max(scaleY, 1.0);
                }
            }

            _lastMapGray?.Dispose();
            _lastMotionFix = null;
            _lastMapGray = currentGray.Clone();
            _lastMapPlayerPx = currentPlayerPx;
            _lastPxPerCellX = pxPerCellX;
            _lastPxPerCellY = pxPerCellY;
        }

        return (dCol, dRow, response);
    }

    private double? RefreshMapAnchorFrame(
        Mat centeredFrame,
        MapPlayerLocateFrameResult centeredLocate,
        Point2d centeredPlayerPx,
        double pxPerCellX,
        double pxPerCellY,
        CacheGridFix? fix = null,
        bool measureMotion = false)
    {
        using var gray = BuildMaskedMapGray(centeredFrame, centeredLocate);
        var pixel = ToInteriorPixel(centeredPlayerPx, centeredFrame);
        lock (_gate)
        {
            double? yaw = null;
            if (measureMotion && fix is not null && _lastMotionFix is not null && _lastMapGray is not null &&
                _lastMapPlayerPx is { } previous && centeredLocate.Primary?.NameplateBBox is not null)
                yaw = MapAvatarMotion.Measure(_lastMapGray, gray, ToInteriorPixel(previous, centeredFrame), pixel, _lastMotionFix, fix);
            _lastMotionFix = centeredLocate.Primary?.NameplateBBox is null ? null : fix;
            _lastMapGray?.Dispose();
            _lastMapGray = gray.Clone();
            _lastMapPlayerPx = centeredPlayerPx;
            _lastPxPerCellX = pxPerCellX;
            _lastPxPerCellY = pxPerCellY;
            return yaw;
        }
    }

    private static Point2d ToInteriorPixel(Point2d pixel, Mat frame) =>
        new(pixel.X - Math.Round(frame.Width * .08), pixel.Y - Math.Round(frame.Height * .12));

    private static List<string> GetEdgeRecenterPanKeys(Point2d playerPx, int width, int height)
    {
        var keys = new List<string>(2);
        double nx = playerPx.X / Math.Max(1, width);
        double ny = playerPx.Y / Math.Max(1, height);
        if (ny < 0.16) keys.Add("W");
        else if (ny > 0.60) keys.Add("S");
        if (nx < 0.16) keys.Add("A");
        else if (nx > 0.84) keys.Add("D");
        return keys;
    }

    private async Task PanOpenMapAsync(IReadOnlyList<string> panKeys, int holdMs, CancellationToken ct)
    {
        var held = new List<string>(2);
        try
        {
            foreach (string k in panKeys)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, k))
                    return;
                held.Add(k);
            }
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < holdMs)
            {
                CheckAbort(ct);
                await Task.Delay(35, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (string k in held)
                AutomationInputHelper.KeyUpSafe(_inputOwner, k);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
        await Task.Delay(200, ct).ConfigureAwait(false);
    }

    private static Mat BuildMaskedMapGray(Mat bgr, MapPlayerLocateFrameResult locateResult)
    {
        // Crop central map interior (excluding top header and bottom friends/facilities bar) and mask moving nameplates.
        int x0 = (int)Math.Round(bgr.Width * 0.08);
        int y0 = (int)Math.Round(bgr.Height * 0.12);
        int w = Math.Max(64, (int)Math.Round(bgr.Width * 0.84));
        int h = Math.Max(64, (int)Math.Round(bgr.Height * 0.62));
        var roi = new Rect(x0, y0, Math.Min(w, bgr.Width - x0), Math.Min(h, bgr.Height - y0));

        using var crop = new Mat(bgr, roi);
        var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        Scalar mean = Cv2.Mean(gray);

        foreach (var ex in MapPlayerLocator.GetViewportExclusions(locateResult))
        {
            var local = new Rect(ex.X - roi.X, ex.Y - roi.Y, ex.Width, ex.Height);
            var clipped = local.Intersect(new Rect(0, 0, gray.Width, gray.Height));
            if (clipped.Width > 0 && clipped.Height > 0)
                gray[clipped].SetTo(mean);
        }
        return gray;
    }

    private async Task<bool> WaitForMapStateAsync(IntPtr hwnd, bool expectMapOpen, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int confirmStreak = 0;
        while (sw.ElapsedMilliseconds < MapToggleTimeoutMs)
        {
            CheckAbort(ct);
            using var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is not null && !frame.Empty())
            {
                var ui = MapUiInspector.InspectMapUi(frame, _mapUiConfig);
                bool matches = expectMapOpen ? ui.IsMapScreen : !ui.IsMapScreen;
                if (matches)
                {
                    if (++confirmStreak >= 2) return true;
                }
                else
                {
                    confirmStreak = 0;
                }
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task CloseMapBackToWorldAsync(IntPtr hwnd, CancellationToken ct)
    {
        for (int i = 0; i < 2; i++)
        {
            using var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is not null && !frame.Empty() && !MapUiInspector.InspectMapUi(frame, _mapUiConfig).IsMapScreen)
                return;

            if (!AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, "M", holdMs: 45))
                return;

            if (await WaitForMapStateAsync(hwnd, expectMapOpen: false, ct).ConfigureAwait(false))
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                return;
            }
        }
    }

    private void TryCloseMapBestEffort(IntPtr hwnd)
    {
        try
        {
            using var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is not null && !frame.Empty() && MapUiInspector.InspectMapUi(frame, _mapUiConfig).IsMapScreen)
                AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, "M", holdMs: 45);
        }
        catch
        {
            // best effort
        }
    }

    private bool EnsureGameForeground(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed())
            return false;

        if (!_processDetector.IsGameForeground())
        {
            _processDetector.ActivateGameWindow();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1200)
            {
                if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed())
                    return false;
                if (_processDetector.IsGameForeground())
                {
                    Thread.Sleep(160);
                    return true;
                }
                Thread.Sleep(40);
            }
            return _processDetector.IsGameForeground();
        }
        return true;
    }

    private void CheckAbort(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed())
            throw new OperationCanceledException("F12 急停触发。");
        if (!_processDetector.IsGameForeground())
            throw new OperationCanceledException("游戏窗口失去焦点。");
    }

    private (string? Primary, string? Secondary) PredictEdgeSweepKeys()
    {
        var cur = Current;
        var topo = _islandContext?.Map?.Topology;
        if (!cur.IsCacheRegistered || topo is null || topo.Cols <= 0 || topo.Rows <= 0)
            return (null, null);
        return ComputeEdgeSweepKeys(cur.GridCol, cur.GridRow, topo.Cols, topo.Rows);
    }

    internal static bool ShouldAutoLearnPlayerName(MapPlayerLocateFrameResult locate, MapPlayerDetection primary) =>
        locate.AllDetections.Count == 1 &&
        primary.OrangeArrow is { IsBlurred: false, Confidence: >= 0.80 } &&
        !string.IsNullOrWhiteSpace(primary.NameText) &&
        primary.NameText.Trim().Length >= 2;

    internal static (string? Primary, string? Secondary) ComputeEdgeSweepKeys(
        double col, double row, int width, int height)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(col) || !double.IsFinite(row))
            return (null, null);
        double relX = (col - width * 0.5) / (width * 0.5);
        double relY = (row - height * 0.5) / (height * 0.5);
        string? keyX = Math.Abs(relX) >= 0.35 ? (relX < 0 ? "A" : "D") : null;
        string? keyY = Math.Abs(relY) >= 0.35 ? (relY > 0 ? "S" : "W") : null;
        if (keyX is not null && keyY is not null)
            return Math.Abs(relX) >= Math.Abs(relY) ? (keyX, keyY) : (keyY, keyX);
        return (keyX ?? keyY, null);
    }

    private static MapReprobeObservation Fail(string message, string? savedPath = null) => new(
        Succeeded: false,
        Message: message,
        ArrowWorldYawDeg: 0,
        TrueCameraYawDeg: 0,
        PlayerPixel: default,
        PxPerCellX: 0,
        PxPerCellY: 0,
        MeasuredDeltaCol: null,
        MeasuredDeltaRow: null,
        PhaseCorrelationResponse: 0,
        UsedChunkGridScale: false,
        SavedFramePath: savedPath,
        OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);

    public void Dispose()
    {
        lock (_gate)
        {
            _lastMapGray?.Dispose();
            _lastMapGray = null;
        }
    }
}
