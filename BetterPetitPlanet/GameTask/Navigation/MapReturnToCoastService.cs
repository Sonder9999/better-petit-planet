using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

public enum MapPanDirection
{
    South = 0,
    West = 1,
    North = 2,
    East = 3
}

public sealed record BigMapPlayerLocation(
    bool Found,
    double X,
    double Y,
    double YawDeg,
    bool YawKnown,
    OffscreenDirection OffscreenHint,
    string Source,
    int StepsUsed = 0)
{
    public static BigMapPlayerLocation NotFound(int stepsUsed = 0) =>
        new(false, 0, 0, 0, false, OffscreenDirection.None, "not_found", stepsUsed);
}

public sealed record OuterCoastResult(
    bool Found,
    Point2D CoastPointPx,
    double DistancePx,
    double BearingDeg,
    int OuterSeaPixelCount,
    int FilteredInlandPixelCount)
{
    public static OuterCoastResult NotFound(int filteredInland = 0) =>
        new(false, new Point2D(0, 0), double.PositiveInfinity, 0.0, 0, filteredInland);
}

public sealed class MapReturnToCoastOptions
{
    public string? PlayerNickname { get; set; }
    public double MaxDurationSec { get; set; } = 60.0;
    public double DegPerPx { get; set; } = 0.14;
    public bool EnableAutoSprint { get; set; } = true;
    public bool PlaceTemporaryBeacon { get; set; }
    public int MaxOffscreenFollowSteps { get; set; } = 3;
    public int MaxSpiralSteps { get; set; } = 16;
    public double EdgeHitMadThreshold { get; set; } = 1.5;
    public int NearshoreConfirmFrames { get; set; } = 2;
    public int LoopIntervalMs { get; set; } = 90;
}

public sealed record MapReturnToCoastResult(
    bool Success,
    string Reason,
    BigMapPlayerLocation? PlayerLocation,
    OuterCoastResult? CoastInfo,
    double ElapsedSec);

/// <summary>
/// Multi-ring spiral map pan planner in South -> West -> North -> East order
/// with boundary-hit pruning (MAD &lt; 1.5) up to 16 steps for expanded islands.
/// </summary>
public sealed class MapSpiralPlanner
{
    private static readonly MapPanDirection[] Order =
    [
        MapPanDirection.South,
        MapPanDirection.West,
        MapPanDirection.North,
        MapPanDirection.East
    ];

    private readonly int _maxSteps;
    private readonly double _edgeHitMadThreshold;
    private readonly HashSet<MapPanDirection> _blockedDirections = [];
    private readonly Queue<MapPanDirection> _queue = new();
    private int _executedSteps;

    public int ExecutedSteps => _executedSteps;
    public IReadOnlyCollection<MapPanDirection> BlockedDirections => _blockedDirections;

    public MapSpiralPlanner(int maxSteps = 16, double edgeHitMadThreshold = 1.5)
    {
        _maxSteps = Math.Clamp(maxSteps, 1, 64);
        _edgeHitMadThreshold = Math.Max(0.1, edgeHitMadThreshold);
        BuildSpiralQueue();
    }

    private void BuildSpiralQueue()
    {
        int legLen = 1;
        int dirIdx = 0;
        while (_queue.Count < _maxSteps * 3)
        {
            for (int repeat = 0; repeat < 2; repeat++)
            {
                var dir = Order[dirIdx % Order.Length];
                for (int step = 0; step < legLen; step++)
                    _queue.Enqueue(dir);
                dirIdx++;
            }
            legLen++;
        }
    }

    public bool TryGetNextDirection(out MapPanDirection direction)
    {
        while (_executedSteps < _maxSteps && _queue.Count > 0)
        {
            var candidate = _queue.Dequeue();
            if (_blockedDirections.Contains(candidate))
                continue;

            _executedSteps++;
            direction = candidate;
            return true;
        }

        direction = default;
        return false;
    }

    public void ReportStepMad(MapPanDirection direction, double frameMad)
    {
        if (frameMad < _edgeHitMadThreshold)
            _blockedDirections.Add(direction);
    }

    /// <summary>
    /// Converts desired map exploration direction into normalized mouse drag endpoints.
    /// Dragging the map opposite to the exploration direction reveals terrain in that direction.
    /// </summary>
    public static (double StartX, double StartY, double EndX, double EndY) GetDragEndpoints(MapPanDirection direction) =>
        direction switch
        {
            MapPanDirection.South => (0.50, 0.70, 0.50, 0.30),
            MapPanDirection.North => (0.50, 0.30, 0.50, 0.70),
            MapPanDirection.West => (0.30, 0.50, 0.70, 0.50),
            MapPanDirection.East => (0.70, 0.50, 0.30, 0.50),
            _ => (0.50, 0.50, 0.50, 0.50)
        };
}

/// <summary>
/// 2D big-map player locator, border-connected outer-sea coastline calculator (excluding inland lakes),
/// and automated inland-to-coast return service with guaranteed map/beacon/key cleanup.
/// </summary>
public sealed class MapReturnToCoastService
{
    private readonly INavigationRuntimeAdapter _runtime;
    private readonly IOcrEngine? _ocrEngine;
    private readonly ILogger? _logger;

    public MapReturnToCoastService(
        INavigationRuntimeAdapter runtime,
        IOcrEngine? ocrEngine = null,
        ILogger? logger = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _ocrEngine = ocrEngine;
        _logger = logger;
    }

    /// <summary>
    /// Masks out big-map UI chrome: top-left planet name, bottom-left neighbor bar,
    /// left-side zoom icons, and top-right region toggle.
    /// </summary>
    public static void ApplyBigMapUiExclusionMask(Mat mat, Scalar fillValue)
    {
        if (mat is null || mat.Empty())
            return;

        int w = mat.Width;
        int h = mat.Height;
        // Top-left planet name banner
        Cv2.Rectangle(mat, NavigationVisionHelper.ScaleRoi(w, h, 0, 0, 358, 102), fillValue, -1);
        // Bottom-left neighbor/friend bar
        Cv2.Rectangle(mat, NavigationVisionHelper.ScaleRoi(w, h, 0, 604, 560, 116), fillValue, -1);
        // Left-side zoom icons
        Cv2.Rectangle(mat, NavigationVisionHelper.ScaleRoi(w, h, 0, 144, 90, 460), fillValue, -1);
        // Top-right toggle badge
        Cv2.Rectangle(mat, NavigationVisionHelper.ScaleRoi(w, h, 948, 0, 332, 88), fillValue, -1);
    }

    /// <summary>
    /// Dual-path player localization on a single big-map frame:
    /// orange directional triangle/dot (with big-map UI regions masked out) plus optional nickname OCR fallback.
    /// </summary>
    public static BigMapPlayerLocation DetectPlayerInBigMapFrame(
        Mat mapBgr,
        IOcrEngine? ocrEngine = null,
        string? playerNickname = null)
    {
        if (mapBgr is null || mapBgr.Empty() || mapBgr.Width < 64 || mapBgr.Height < 64)
            return BigMapPlayerLocation.NotFound();

        using var masked = mapBgr.Clone();
        ApplyBigMapUiExclusionMask(masked, Scalar.Black);

        var pose = PlayerMapLocator.DetectBestPlayerPose(masked, applyUiMask: true);
        if (pose is not null)
        {
            if (pose.Kind == PlayerDetectionKind.OffscreenArrow)
            {
                return new BigMapPlayerLocation(
                    Found: false,
                    X: pose.CenterX,
                    Y: pose.CenterY,
                    YawDeg: pose.YawDeg,
                    YawKnown: false,
                    OffscreenHint: pose.Offscreen,
                    Source: "offscreen_arrow");
            }

            return new BigMapPlayerLocation(
                Found: true,
                X: pose.CenterX,
                Y: pose.CenterY,
                YawDeg: pose.YawDeg,
                YawKnown: pose.YawKnown,
                OffscreenHint: OffscreenDirection.None,
                Source: pose.Kind == PlayerDetectionKind.OrangeTriangle ? "orange_triangle" : "orange_dot");
        }

        // Optional Path B: nickname OCR over bright nameplate candidates
        if (ocrEngine is { IsAvailable: true } && !string.IsNullOrWhiteSpace(playerNickname))
        {
            var ocrHit = TryLocateByNicknameOcr(masked, ocrEngine, playerNickname.Trim());
            if (ocrHit is not null)
                return ocrHit;
        }

        return BigMapPlayerLocation.NotFound();
    }

    /// <summary>
    /// Computes the nearest outer-ocean coastline point and compass bearing from <paramref name="playerPx"/>.
    /// Strictly retains only ocean connected components touching the 4 viewport borders,
    /// completely excluding inland lakes and disconnected streams.
    /// </summary>
    public static OuterCoastResult FindNearestOuterCoastBearing(Mat mapBgr, Point2D playerPx, bool applyUiMask = true)
    {
        if (mapBgr is null || mapBgr.Empty() || mapBgr.Width < 32 || mapBgr.Height < 32)
            return OuterCoastResult.NotFound();

        int w = mapBgr.Width;
        int h = mapBgr.Height;

        using var hsv = new Mat();
        Cv2.CvtColor(mapBgr, hsv, ColorConversionCodes.BGR2HSV);

        using var seaMask = new Mat();
        Cv2.InRange(hsv, new Scalar(88, 55, 65), new Scalar(128, 255, 250), seaMask);

        if (applyUiMask)
            ApplyBigMapUiExclusionMask(seaMask, Scalar.Black);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        Cv2.MorphologyEx(seaMask, seaMask, MorphTypes.Open, kernel);
        Cv2.MorphologyEx(seaMask, seaMask, MorphTypes.Close, kernel);

        using var labels = new Mat();
        int numLabels = Cv2.ConnectedComponents(seaMask, labels, PixelConnectivity.Connectivity4, MatType.CV_32S);
        if (numLabels <= 1)
            return OuterCoastResult.NotFound();

        var borderLabels = new HashSet<int>();
        for (int c = 0; c < w; c++)
        {
            int topLabel = labels.At<int>(0, c);
            if (topLabel > 0) borderLabels.Add(topLabel);
            int botLabel = labels.At<int>(h - 1, c);
            if (botLabel > 0) borderLabels.Add(botLabel);
        }
        for (int r = 0; r < h; r++)
        {
            int leftLabel = labels.At<int>(r, 0);
            if (leftLabel > 0) borderLabels.Add(leftLabel);
            int rightLabel = labels.At<int>(r, w - 1);
            if (rightLabel > 0) borderLabels.Add(rightLabel);
        }

        int totalSeaPixels = Cv2.CountNonZero(seaMask);
        if (borderLabels.Count == 0)
            return OuterCoastResult.NotFound(totalSeaPixels);

        using var outerSeaMask = new Mat(h, w, MatType.CV_8UC1, Scalar.Black);
        var labelIndexer = labels.GetGenericIndexer<int>();
        var outIndexer = outerSeaMask.GetGenericIndexer<byte>();

        int outerCount = 0;
        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                int lbl = labelIndexer[r, c];
                if (lbl > 0 && borderLabels.Contains(lbl))
                {
                    outIndexer[r, c] = 255;
                    outerCount++;
                }
            }
        }

        int filteredInland = Math.Max(0, totalSeaPixels - outerCount);
        if (outerCount == 0)
            return OuterCoastResult.NotFound(filteredInland);

        // If player is already on/inside outer sea pixel, distance is 0.
        int pxInt = Math.Clamp((int)Math.Round(playerPx.X), 0, w - 1);
        int pyInt = Math.Clamp((int)Math.Round(playerPx.Y), 0, h - 1);
        if (outIndexer[pyInt, pxInt] > 0)
        {
            return new OuterCoastResult(true, playerPx, 0.0, 0.0, outerCount, filteredInland);
        }

        Cv2.FindContours(outerSeaMask, out var contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
        double bestDistSq = double.PositiveInfinity;
        Point2D bestPt = default;
        bool found = false;

        foreach (var cnt in contours)
        {
            foreach (var pt in cnt)
            {
                double dx = pt.X - playerPx.X;
                double dy = pt.Y - playerPx.Y;
                double dSq = dx * dx + dy * dy;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestPt = new Point2D(pt.X, pt.Y);
                    found = true;
                }
            }
        }

        if (!found)
            return OuterCoastResult.NotFound(filteredInland);

        double distPx = Math.Sqrt(bestDistSq);
        double bearingDeg = MetricField.WrapDeg360(
            Math.Atan2(bestPt.X - playerPx.X, -(bestPt.Y - playerPx.Y)) * (180.0 / Math.PI));

        return new OuterCoastResult(true, bestPt, distPx, bearingDeg, outerCount, filteredInland);
    }

    /// <summary>
    /// Opens the M big map and locates the player via first-screen detection,
    /// up to 3 offscreen-arrow follow steps, and up to 16 spiral pan steps (South->West->North->East)
    /// with MAD &lt; 1.5 edge-hit pruning.
    /// </summary>
    public async Task<(BigMapPlayerLocation Location, Mat? LastMapFrame)> LocatePlayerOnMapAsync(
        MapReturnToCoastOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var opt = options ?? new MapReturnToCoastOptions();
        int steps = 0;

        using var initialFrame = _runtime.CaptureClientFrame(out var clientRect);
        if (initialFrame is null || initialFrame.Empty())
            return (BigMapPlayerLocation.NotFound(), null);

        var first = DetectPlayerInBigMapFrame(initialFrame, _ocrEngine, opt.PlayerNickname);
        if (first.Found)
            return (first with { StepsUsed = 0 }, initialFrame.Clone());

        // Phase 1: Follow offscreen edge arrow up to 3 steps
        var currentOffscreen = first.OffscreenHint;
        Mat prevFrame = initialFrame.Clone();
        try
        {
            for (int i = 0; i < opt.MaxOffscreenFollowSteps && currentOffscreen != OffscreenDirection.None; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_runtime.IsForeground() || _runtime.IsEmergencyStopPressed())
                    return (BigMapPlayerLocation.NotFound(steps), null);

                var (sdx, sdy) = PlayerMapLocator.ComputeOffscreenFollowSwipe(currentOffscreen);
                double nxDelta = sdx / NavigationVisionHelper.BaseWidth;
                double nyDelta = sdy / NavigationVisionHelper.BaseHeight;
                _runtime.DragNormalized(
                    clientRect,
                    0.50 - nxDelta * 0.5,
                    0.50 - nyDelta * 0.5,
                    0.50 + nxDelta * 0.5,
                    0.50 + nyDelta * 0.5,
                    240);
                steps++;
                progress?.Report($"追踪大地图边缘指示（第 {steps} 步）...");
                await Task.Delay(260, cancellationToken).ConfigureAwait(false);

                using var next = _runtime.CaptureClientFrame(out clientRect);
                if (next is null || next.Empty())
                    break;

                var det = DetectPlayerInBigMapFrame(next, _ocrEngine, opt.PlayerNickname);
                if (det.Found)
                    return (det with { StepsUsed = steps }, next.Clone());

                currentOffscreen = det.OffscreenHint;
                prevFrame.Dispose();
                prevFrame = next.Clone();
            }

            // Phase 2: Multi-ring spiral scan (South -> West -> North -> East, max 16 steps, MAD < 1.5 pruning)
            var spiral = new MapSpiralPlanner(opt.MaxSpiralSteps, opt.EdgeHitMadThreshold);
            while (spiral.TryGetNextDirection(out var dir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_runtime.IsForeground() || _runtime.IsEmergencyStopPressed())
                    return (BigMapPlayerLocation.NotFound(steps), null);

                var (sx, sy, ex, ey) = MapSpiralPlanner.GetDragEndpoints(dir);
                _runtime.DragNormalized(clientRect, sx, sy, ex, ey, 260);
                steps++;
                progress?.Report($"螺旋扫图定位玩家（第 {steps}/{opt.MaxSpiralSteps} 步）...");
                await Task.Delay(280, cancellationToken).ConfigureAwait(false);

                using var next = _runtime.CaptureClientFrame(out clientRect);
                if (next is null || next.Empty())
                    break;

                double mad = NavigationVisionHelper.ComputeCenterMad(prevFrame, next);
                spiral.ReportStepMad(dir, mad);

                var det = DetectPlayerInBigMapFrame(next, _ocrEngine, opt.PlayerNickname);
                if (det.Found)
                    return (det with { StepsUsed = steps }, next.Clone());

                prevFrame.Dispose();
                prevFrame = next.Clone();
            }

            return (BigMapPlayerLocation.NotFound(steps), null);
        }
        finally
        {
            prevFrame.Dispose();
        }
    }

    /// <summary>
    /// Full inland-to-coast return pipeline:
    /// opens M map, locates player, computes nearest border-connected outer coast bearing,
    /// closes map, turns and runs toward coast until 2 consecutive frames confirm nearshore water (y &gt;= 0.48*h).
    /// Always releases keys, clears temporary map beacon, and closes map UI in try/finally.
    /// </summary>
    public async Task<MapReturnToCoastResult> ReturnToCoastAsync(
        MapReturnToCoastOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var opt = options ?? new MapReturnToCoastOptions();
        var sw = Stopwatch.StartNew();
        bool mapOpened = false;
        bool temporaryBeaconPlaced = false;
        ClientWindowRect lastRect = default;
        BigMapPlayerLocation? playerLoc = null;
        OuterCoastResult? coastInfo = null;

        try
        {
            if (!_runtime.EnsureForeground(2500))
                return new MapReturnToCoastResult(false, "游戏窗口未处于前台，已取消返海", null, null, sw.Elapsed.TotalSeconds);

            progress?.Report("打开大地图定位玩家...");
            if (!_runtime.TryTapKey("M", 55))
                return new MapReturnToCoastResult(false, "无法发送 M 键打开大地图", null, null, sw.Elapsed.TotalSeconds);

            mapOpened = true;
            await Task.Delay(480, cancellationToken).ConfigureAwait(false);

            var (loc, mapFrame) = await LocatePlayerOnMapAsync(opt, progress, cancellationToken).ConfigureAwait(false);
            playerLoc = loc;
            using (mapFrame)
            {
                if (!loc.Found || mapFrame is null)
                    return new MapReturnToCoastResult(false, "未能在大地图上定位玩家位置", loc, null, sw.Elapsed.TotalSeconds);

                coastInfo = FindNearestOuterCoastBearing(mapFrame, new Point2D(loc.X, loc.Y), applyUiMask: true);
                if (!coastInfo.Found)
                    return new MapReturnToCoastResult(false, "未在当前大地图视口检测到连通外海", loc, coastInfo, sw.Elapsed.TotalSeconds);

                if (opt.PlaceTemporaryBeacon && coastInfo.DistancePx > 12.0)
                {
                    using var probe = _runtime.CaptureClientFrame(out lastRect);
                    double normX = Math.Clamp(coastInfo.CoastPointPx.X / Math.Max(1, mapFrame.Width), 0.05, 0.95);
                    double normY = Math.Clamp(coastInfo.CoastPointPx.Y / Math.Max(1, mapFrame.Height), 0.05, 0.95);
                    _runtime.ClickNormalized(lastRect, normX, normY);
                    temporaryBeaconPlaced = true;
                    await Task.Delay(180, cancellationToken).ConfigureAwait(false);
                }
            }

            // Close map before walking
            _runtime.TryTapKey("M", 55);
            mapOpened = false;
            await Task.Delay(380, cancellationToken).ConfigureAwait(false);

            // Turn camera toward outer coast bearing if player yaw is known
            if (playerLoc.YawKnown && opt.DegPerPx > 1e-4)
            {
                double deltaDeg = ((coastInfo.BearingDeg - playerLoc.YawDeg + 540.0) % 360.0) - 180.0;
                int totalMouseDx = (int)Math.Round(deltaDeg / opt.DegPerPx);
                await SmoothTurnAsync(totalMouseDx, cancellationToken).ConfigureAwait(false);
            }

            progress?.Report($"沿方位 {coastInfo.BearingDeg:F0} 度直线返海...");
            var avoidance = new ObstacleAvoidanceStateMachine();
            int consecutiveNearshore = 0;
            bool wHeld = false;
            bool shiftHeld = false;
            long lastTickMs = Environment.TickCount64;
            Mat? prevFrame = null;

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (sw.Elapsed.TotalSeconds >= Math.Max(8.0, opt.MaxDurationSec))
                        return new MapReturnToCoastResult(false, "返海超时，已安全停机", playerLoc, coastInfo, sw.Elapsed.TotalSeconds);

                    if (_runtime.IsEmergencyStopPressed())
                        return new MapReturnToCoastResult(false, "检测到 F12 紧急停止，已释放按键", playerLoc, coastInfo, sw.Elapsed.TotalSeconds);

                    if (!_runtime.IsForeground())
                        return new MapReturnToCoastResult(false, "游戏窗口失去前台焦点，已安全停机", playerLoc, coastInfo, sw.Elapsed.TotalSeconds);

                    using var frame = _runtime.CaptureClientFrame(out lastRect);
                    if (frame is null || frame.Empty())
                    {
                        await Task.Delay(opt.LoopIntervalMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    long nowMs = Environment.TickCount64;
                    double dtSec = Math.Clamp((nowMs - lastTickMs) / 1000.0, 0.02, 0.5);
                    lastTickMs = nowMs;

                    // Nearshore water detection strictly in lower viewport (y >= 0.48 * h), 2 consecutive frames
                    var nearshore = NavigationVisionHelper.DetectNearshoreWater(frame);
                    if (nearshore.Detected)
                    {
                        consecutiveNearshore++;
                        if (consecutiveNearshore >= opt.NearshoreConfirmFrames)
                        {
                            _logger?.LogInformation("[MapReturn] 连续 {Frames} 帧确认近岸海水，返海完成", consecutiveNearshore);
                            return new MapReturnToCoastResult(true, "已返回外海近岸区域", playerLoc, coastInfo, sw.Elapsed.TotalSeconds);
                        }
                    }
                    else
                    {
                        consecutiveNearshore = 0;
                    }

                    if (!wHeld)
                        wHeld = _runtime.TryKeyDown("W");

                    if (opt.EnableAutoSprint && wHeld)
                    {
                        var sprint = NavigationVisionHelper.DetectSprintGlow(frame);
                        if (sprint.IsGlowing && !shiftHeld)
                            shiftHeld = _runtime.TryKeyDown("LShift");
                        else if (!sprint.IsGlowing && shiftHeld)
                        {
                            _runtime.KeyUpSafe("LShift");
                            shiftHeld = false;
                        }
                    }

                    if (prevFrame is not null && wHeld)
                    {
                        double mad = NavigationVisionHelper.ComputeCenterMad(prevFrame, frame);
                        var (seaLeft, seaRight) = NavigationVisionHelper.DetectSideSeaPresence(frame);
                        var action = avoidance.Update(mad, true, dtSec, seaLeft, seaRight);
                        if (action is not null)
                        {
                            if (action.State == ObstacleAvoidanceState.Failed)
                                return new MapReturnToCoastResult(false, action.Reason, playerLoc, coastInfo, sw.Elapsed.TotalSeconds);

                            _runtime.ReleaseAllMovementKeys();
                            wHeld = false;
                            shiftHeld = false;
                            await ExecuteShortDetourAsync(action, cancellationToken).ConfigureAwait(false);
                            prevFrame.Dispose();
                            prevFrame = null;
                            continue;
                        }
                    }

                    prevFrame?.Dispose();
                    prevFrame = frame.Clone();
                    await Task.Delay(opt.LoopIntervalMs, cancellationToken).ConfigureAwait(false);
                }

                return new MapReturnToCoastResult(false, "用户已取消返海", playerLoc, coastInfo, sw.Elapsed.TotalSeconds);
            }
            finally
            {
                prevFrame?.Dispose();
                _runtime.ReleaseAllMovementKeys();
            }
        }
        catch (OperationCanceledException)
        {
            return new MapReturnToCoastResult(false, "返海任务已取消", playerLoc, coastInfo, sw.Elapsed.TotalSeconds);
        }
        finally
        {
            _runtime.ReleaseAllMovementKeys();
            CleanupTemporaryBeaconAndMap(temporaryBeaconPlaced, mapOpened, lastRect);
        }
    }

    private void CleanupTemporaryBeaconAndMap(bool temporaryBeaconPlaced, bool mapStillOpen, ClientWindowRect rect)
    {
        try
        {
            if (!_runtime.IsForeground())
                return;

            if (temporaryBeaconPlaced)
            {
                if (!mapStillOpen)
                {
                    _runtime.TryTapKey("M", 50);
                    Thread.Sleep(260);
                    mapStillOpen = true;
                }

                if (rect.Width > 0 && rect.Height > 0)
                {
                    // Click cancel-tracking button region if present, then close map
                    _runtime.ClickNormalized(rect, 0.50, 0.50, 35);
                    Thread.Sleep(120);
                }
            }

            if (mapStillOpen)
            {
                _runtime.TryTapKey("ESC", 50);
            }
        }
        catch
        {
            // best effort cleanup in finally
        }
    }

    private async Task SmoothTurnAsync(int totalMouseDx, CancellationToken cancellationToken)
    {
        if (Math.Abs(totalMouseDx) < 5)
            return;
        int steps = Math.Clamp(Math.Abs(totalMouseDx) / 45, 3, 16);
        int perStep = totalMouseDx / steps;
        for (int i = 0; i < steps; i++)
        {
            if (cancellationToken.IsCancellationRequested || !_runtime.IsForeground())
                break;
            _runtime.MoveMouseRelative(perStep, 0);
            await Task.Delay(22, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ExecuteShortDetourAsync(ObstacleAvoidanceAction action, CancellationToken cancellationToken)
    {
        try
        {
            if (_runtime.TryKeyDown("S"))
            {
                await Task.Delay(action.BackupMs, cancellationToken).ConfigureAwait(false);
                _runtime.KeyUpSafe("S");
            }
            if (_runtime.TryKeyDown(action.StrafeKey))
            {
                await Task.Delay(action.StrafeMs, cancellationToken).ConfigureAwait(false);
                _runtime.KeyUpSafe(action.StrafeKey);
            }
            if (_runtime.TryKeyDown("W"))
            {
                if (action.TryJump)
                    _runtime.TryTapKey("Space", 55);
                await Task.Delay(action.ForwardArcMs, cancellationToken).ConfigureAwait(false);
                _runtime.KeyUpSafe("W");
            }
        }
        finally
        {
            _runtime.ReleaseAllMovementKeys();
        }
    }

    private static BigMapPlayerLocation? TryLocateByNicknameOcr(Mat maskedBgr, IOcrEngine ocrEngine, string nickname)
    {
        using var gray = new Mat();
        Cv2.CvtColor(maskedBgr, gray, ColorConversionCodes.BGR2GRAY);
        using var bright = new Mat();
        Cv2.Threshold(gray, bright, 210, 255, ThresholdTypes.Binary);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(15, 5));
        Cv2.Dilate(bright, bright, kernel);

        Cv2.FindContours(bright, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var cnt in contours)
        {
            var box = Cv2.BoundingRect(cnt);
            if (box.Width < 28 || box.Height < 10 || box.Width > maskedBgr.Width * 0.35 || box.Height > 60)
                continue;

            int x = Math.Max(0, box.X - 6);
            int y = Math.Max(0, box.Y - 4);
            int w = Math.Min(maskedBgr.Width - x, box.Width + 12);
            int h = Math.Min(maskedBgr.Height - y, box.Height + 8);
            using var crop = new Mat(maskedBgr, new Rect(x, y, w, h));

            string? text = null;
            try
            {
                text = ocrEngine.Recognize(crop)?.Trim();
            }
            catch
            {
                // ignore single-crop OCR failure
            }

            if (!string.IsNullOrWhiteSpace(text) &&
                text.Contains(nickname, StringComparison.OrdinalIgnoreCase))
            {
                return new BigMapPlayerLocation(
                    Found: true,
                    X: x + w * 0.5,
                    Y: y + h * 0.5,
                    YawDeg: 0.0,
                    YawKnown: false,
                    OffscreenHint: OffscreenDirection.None,
                    Source: "nickname_ocr");
            }
        }

        return null;
    }
}
