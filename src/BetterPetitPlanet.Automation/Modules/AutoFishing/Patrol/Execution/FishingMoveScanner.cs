using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Perception.Fishing;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

internal readonly record struct MoveScanResult(
    bool HasCastable,
    bool HasCenteredMoveTarget,
    int RawCount,
    int CastableCount,
    double BestNormX,
    double BestNormY,
    double BestDist,
    float BestConf);

/// <summary>
/// Fast mid-walk YOLO shadow scanner + bounded CoastApproach positioning for SpotTour patrol.
/// Runs inside GroundMotion's 80ms frame loop without permanent shutdown on single-frame latency spikes.
/// </summary>
internal sealed class FishingMoveScanner
{
    internal const double BankPatrolMinNormX = 0.14;
    internal const double BankPatrolMaxNormX = 0.86;
    internal const double BankPatrolMinNormY = 0.105;
    internal const double BankPatrolMaxNormY = 0.66;
    internal const double BankPatrolMinDist = 0.06;
    internal const double BankPatrolMaxDist = 0.49;
    internal const float BankPatrolMinConfidence = 0.28f;

    private readonly YOLOModelManager? _models;
    private readonly Func<FishingShadowPreference> _preference;
    private readonly FishingTourConfig _tourConfig;
    private readonly bool _isInland;
    private readonly Func<long> _clockMs;
    private readonly Func<Mat, Func<double, double, bool>?, MoveScanResult>? _quickScanOverride;
    private readonly FishingHotspotRecorder? _hotspots;
    private readonly object _scanGate = new();

    private long _cooldownUntilMs;
    private long _lastHitMs = long.MinValue;
    private int _consecutiveHits;
    private int _consecutiveSlowScans;
    private bool _confirmingApproach;
    private MoveScanResult? _approachHint;
    private bool _inOpportunisticFish;

    public FishingMoveScanner(
        YOLOModelManager? models,
        Func<FishingShadowPreference> preference,
        FishingTourConfig tourConfig,
        bool isInland,
        FishingHotspotRecorder? hotspots = null,
        Func<long>? clockMs = null,
        Func<Mat, Func<double, double, bool>?, MoveScanResult>? quickScanOverride = null)
    {
        _models = models;
        _preference = preference;
        _tourConfig = tourConfig;
        _isInland = isInland;
        _hotspots = hotspots;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _quickScanOverride = quickScanOverride;
    }

    private CoastApproachConfig Approach => _tourConfig.CoastApproach ?? new CoastApproachConfig();
    public bool IsEnabled => _quickScanOverride is not null || (_models is not null && _models.HasModel(VisionModelKeys.Fishing));

    internal MoveScanResult? ConsumeApproachHint()
    {
        var hint = _approachHint;
        _approachHint = null;
        return hint;
    }

    internal void BeginOpportunistic() => _inOpportunisticFish = true;

    internal void EndOpportunistic(FishingStopOutcome outcome)
    {
        _inOpportunisticFish = false;
        long cooldownMs = outcome == FishingStopOutcome.Caught ? 1200 : 2500;
        _cooldownUntilMs = _clockMs() + cooldownMs;
    }

    internal bool CanApproach(MoveScanResult scan) =>
        !_isInland && scan.RawCount > 0 &&
        scan.BestConf >= Approach.MinConfidence &&
        scan.BestNormX >= Approach.MinX && scan.BestNormX <= Approach.MaxX &&
        scan.BestNormY >= Approach.MinY && scan.BestNormY <= Approach.MaxY &&
        scan.BestDist >= BankPatrolMinDist && scan.BestDist <= Approach.MaxDistance;

    internal bool TryMoveScan(
        Mat frame,
        TwinFrame pose,
        PatrolStop? visibleStop,
        INavGridProvider grid,
        Action<bool>? onSample = null)
    {
        if (_inOpportunisticFish || !IsEnabled || frame is null || frame.Empty())
            return false;
        long now = _clockMs();
        if (now < _cooldownUntilMs)
            return false;
        if (!pose.PositionValid || !pose.NorthTrusted || !pose.PitchLocked)
            return false;
        if (visibleStop is null && !IsNearCoastWater(grid, pose.State))
            return false;

        double waterYaw = visibleStop?.WaterYawDeg ?? pose.State.CameraYawDeg;
        Func<double, double, bool>? filter = _isInland && visibleStop is { } target
            ? (nx, ny) => InlandLakeFishingStrategy.InCastWindow(target, pose.State, nx, ny, grid)
            : null;

        long scanStartMs = _clockMs();
        var scan = QuickScan(frame, filter);
        long scanElapsedMs = Math.Max(0, _clockMs() - scanStartMs);
        if (scanElapsedMs > 420)
        {
            _consecutiveSlowScans++;
            long throttleMs = Math.Min(2500, scanElapsedMs * (1 + Math.Min(_consecutiveSlowScans, 3)));
            _cooldownUntilMs = _clockMs() + throttleMs;
            if (_consecutiveSlowScans == 3)
                Trace.TraceWarning("MoveScanThrottled ThrottleMs={0} LatencyMs={1}", throttleMs, scanElapsedMs);
        }
        else
        {
            _consecutiveSlowScans = 0;
        }

        if (scan.RawCount > 0)
        {
            _hotspots?.RecordShadow(
                grid.Metadata.Key.ToString(),
                pose.State.Col, pose.State.Row, pose.State.Layer,
                waterYaw, pose.State.CameraYawDeg,
                scan.RawCount, scan.CastableCount,
                scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf,
                "move_scan");
        }

        onSample?.Invoke(scan.HasCastable);

        bool approach = !scan.HasCenteredMoveTarget && CanApproach(scan);
        if (!scan.HasCenteredMoveTarget && !approach)
        {
            _consecutiveHits = 0;
            return false;
        }

        bool immediate = scan.HasCenteredMoveTarget && scan.BestConf >= 0.58f &&
            scan.BestNormX is >= 0.14 and <= 0.86 && scan.BestNormY is >= 0.10 and <= 0.64;
        if (_confirmingApproach != approach || _lastHitMs == long.MinValue ||
            now - _lastHitMs > Approach.ConfirmWindowMs)
            _consecutiveHits = 0;
        _confirmingApproach = approach;
        _lastHitMs = now;

        int required = approach ? Math.Max(2, Approach.ConfirmFrames) : 2;
        if (!immediate && ++_consecutiveHits < required)
            return false;

        _consecutiveHits = 0;
        _approachHint = approach ? scan : null;
        Trace.TraceInformation("MoveScanConfirmed Approach={0} Nx={1:F2} Ny={2:F2} Dist={3:F2} Conf={4:F2}",
            approach, scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf);
        return true;
    }

    internal MoveScanResult QuickScan(Mat frame, Func<double, double, bool>? targetFilter = null)
    {
        if (_quickScanOverride is not null)
            return _quickScanOverride(frame, targetFilter);
        if (_models is null || frame is null || frame.Empty())
            return default;

        lock (_scanGate)
        {
            if (!_models.TryDetectMat(VisionModelKeys.Fishing, frame, out var detections))
                return default;
            return EvaluateDetections(detections, frame.Width, frame.Height, _preference(), targetFilter);
        }
    }

    internal static MoveScanResult EvaluateDetections(
        ImmutableArray<YOLODetection> detections,
        int frameWidth,
        int frameHeight,
        FishingShadowPreference preference,
        Func<double, double, bool>? targetFilter = null)
    {
        if (detections.IsDefaultOrEmpty || frameWidth <= 0 || frameHeight <= 0)
            return default;

        double w = Math.Max(1, frameWidth);
        double h = Math.Max(1, frameHeight);
        int rawCount = 0;
        int castableCount = 0;
        bool hasCenteredMoveTarget = false;
        double bestNx = 0, bestNy = 0, bestDist = double.MaxValue;
        float bestConf = 0;
        MoveScanResult rawBest = default;

        foreach (var det in detections)
        {
            var shadowType = det.ClassKey switch
            {
                FishingModelClasses.SingleShadow => ShadowType.SingleShadow,
                FishingModelClasses.FiveSchool => ShadowType.FiveFishSchool,
                FishingModelClasses.GoldenShadow => ShadowType.GoldenShadow,
                _ => ShadowType.None
            };
            if (shadowType == ShadowType.None)
                continue;
            if (preference == FishingShadowPreference.GoldenOnly && shadowType != ShadowType.GoldenShadow)
                continue;

            rawCount++;
            double cx = det.ClientBounds.X + det.ClientBounds.Width / 2.0;
            double cy = det.ClientBounds.Y + det.ClientBounds.Height / 2.0;
            double normX = cx / w;
            double normY = cy / h;
            double dx = (normX - 0.50) * (16.0 / 9.0) * 0.56;
            double dy = normY - 0.54;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            bool inFilter = targetFilter?.Invoke(normX, normY) ?? true;
            float minCastConf = normY < 0.145 ? 0.40f : BankPatrolMinConfidence;
            bool ok = normX >= BankPatrolMinNormX && normX <= BankPatrolMaxNormX &&
                      normY >= BankPatrolMinNormY && normY <= BankPatrolMaxNormY &&
                      dist >= BankPatrolMinDist && dist <= BankPatrolMaxDist &&
                      det.Confidence >= minCastConf && inFilter;
            if (ok)
                castableCount++;
            else if (det.Confidence > rawBest.BestConf)
                rawBest = new(false, false, 0, 0, normX, normY, dist, det.Confidence);

            float minMoveConf = normY < 0.15 ? 0.42f : 0.34f;
            if (inFilter && normX >= 0.16 && normX <= 0.84 && normY >= 0.105 && normY <= 0.64 &&
                dist >= BankPatrolMinDist && dist <= BankPatrolMaxDist && det.Confidence >= minMoveConf)
                hasCenteredMoveTarget = true;

            if (ok && dist < bestDist)
            {
                bestDist = dist;
                bestNx = normX;
                bestNy = normY;
                bestConf = det.Confidence;
            }
        }

        if (castableCount == 0)
            return rawBest with { RawCount = rawCount, HasCenteredMoveTarget = hasCenteredMoveTarget };
        return new MoveScanResult(
            HasCastable: true,
            HasCenteredMoveTarget: hasCenteredMoveTarget,
            RawCount: rawCount,
            CastableCount: castableCount,
            BestNormX: bestNx,
            BestNormY: bestNy,
            BestDist: bestDist == double.MaxValue ? 0 : bestDist,
            BestConf: bestConf);
    }

    internal async Task<bool> ApproachFishAsync(
        INavigationSession session,
        PatrolStop stop,
        MoveScanResult target,
        bool requireApproach,
        CancellationToken ct)
    {
        if (_isInland)
            return false;

        bool moved = false;
        var approach = Approach;
        if (target.BestNormX is > 0 and < 0.34 or > 0.66 and < 1.0)
        {
            moved |= await TrySidestepTowardFishAsync(session, stop.WaterYawDeg, target.BestNormX, approach.LateralMs, ct)
                .ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (requireApproach || target.BestNormY is > 0 and < 0.26 || target.BestDist > 0.34)
        {
            int holdMs = target.BestNormY is > 0 and < 0.16 ? approach.FarForwardMs : approach.ForwardMs;
            moved |= await TryStepTowardWaterAsync(session, stop.WaterYawDeg, holdMs, ct).ConfigureAwait(false);
        }
        return moved;
    }

    private static async Task<bool> TrySidestepTowardFishAsync(
        INavigationSession session, double waterYawDeg, double fishNormX, int holdMs, CancellationToken ct)
    {
        var pose = session.Twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked)
            return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(waterYawDeg - state.CameraYawDeg)) > 55)
            return false;

        bool goLeft = fishNormX < 0.5;
        KeyMask key = goLeft ? KeyMask.A : KeyMask.D;
        double moveYaw = NavMath.Wrap360(state.CameraYawDeg + (goLeft ? -90.0 : 90.0));
        var (ux, uy) = NavMath.Unit(moveYaw);
        double targetCol = state.Col + ux, targetRow = state.Row + uy;
        var spec = session.Grid.Metadata.Spec;
        if (targetCol < 0 || targetCol >= spec.Width || targetRow < 0 || targetRow >= spec.Height)
            return false;
        var targetId = NavMath.Round(new(targetCol, targetRow), state.Layer, spec);
        if (!session.Grid.TryGet(targetId, out var targetCell) || (targetCell.Tags & (Region.Dock | Region.Cliff)) != 0)
            return false;
        if (!CoastContour.Dry(targetCell))
            return false;

        try
        {
            await session.AlignHeadingAsync(moveYaw, ct).ConfigureAwait(false);
            await session.NudgeAsync(key, holdMs, ct).ConfigureAwait(false);
            await session.AlignHeadingAsync(state.CameraYawDeg, ct).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<bool> TryStepTowardWaterAsync(
        INavigationSession session, double waterYawDeg, int holdMs, CancellationToken ct)
    {
        var pose = session.Twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked)
            return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(waterYawDeg - state.CameraYawDeg)) > 55)
            return false;

        var (ux, uy) = NavMath.Unit(state.CameraYawDeg);
        double aheadCol = state.Col + ux, aheadRow = state.Row + uy;
        var spec = session.Grid.Metadata.Spec;
        if (aheadCol < 0 || aheadCol >= spec.Width || aheadRow < 0 || aheadRow >= spec.Height)
            return false;
        var ahead = NavMath.Round(new(aheadCol, aheadRow), state.Layer, spec);
        bool hasAheadCell = session.Grid.TryGet(ahead, out var aheadCell);
        if (hasAheadCell && (aheadCell.Tags & (Region.Dock | Region.Cliff)) != 0)
            return false;

        bool aheadIsWater = hasAheadCell && (aheadCell.Tags & (Region.Water | Region.Ocean)) != 0;
        try
        {
            await session.AlignHeadingAsync(state.CameraYawDeg, ct).ConfigureAwait(false);
            if (aheadIsWater)
                await session.BumpForwardWithoutTwinAsync(holdMs, ct).ConfigureAwait(false);
            else
                await session.NudgeAsync(KeyMask.W, holdMs, ct).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool IsNearCoastWater(INavGridProvider navGrid, TwinState state)
    {
        var center = CoastPatrolSurvey.StartCell(navGrid, state);
        if (navGrid.TryGet(center, out var cur) && (cur.Tags & CoastContour.Band) != 0)
            return true;
        for (int dx = -3; dx <= 3; dx++)
        for (int dy = -3; dy <= 3; dy++)
        {
            var n = new CellId(center.Col + dx, center.Row + dy, center.Layer);
            if (navGrid.TryGet(n, out var cell) && (cell.Tags & CoastContour.Band) != 0)
                return true;
        }
        return false;
    }

    internal static bool CanViewWater(double bodyYaw, double cameraYaw, bool sideCastAllowed)
    {
        double angle = Math.Abs(NavMath.Wrap180(bodyYaw - cameraYaw));
        return angle <= MotionProfile.TurnToleranceDeg ||
            (sideCastAllowed && Math.Abs(angle - 90) <= MotionProfile.TurnToleranceDeg);
    }
}
