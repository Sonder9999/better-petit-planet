using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

/// <summary>Frame interval measured WHILE the movement key was down, in a stable world-view ROI.</summary>
public sealed record NavigationMotionSample(TimeSpan Elapsed, double MeanAbsoluteDifference, double MeanOpticalFlowPixels)
{
    // Optional feasibility-only background measurement; legacy exact-cell motion semantics are unchanged.
    public double? BackgroundTranslationPixels { get; init; }
    public int BackgroundTiles { get; init; }
}
public sealed record NavigationMoveResult(bool InputAccepted, NavigationScope Scope,
    GridCell? ConfirmedCell, IReadOnlyList<NavigationMotionSample> Motion, string Evidence);
public sealed record NavigationPosition(NavigationScope Scope, GridCell Cell, string Evidence);

/// <summary>
/// Caller owns safe key release and fresh M-map localization. MoveAsync must sample world motion during
/// key-down, release the key, then independently localize the endpoint. A key-hold duration is not position.
/// </summary>
public interface ILiveCacheNavigationIo
{
    Task<NavigationPosition?> LocateAsync(CancellationToken cancellationToken);
    Task<NavigationMoveResult> MoveAsync(NavigationEdge edge, string key, int holdMilliseconds, CancellationToken cancellationToken);
}

public sealed record LiveCacheNavigationOptions
{
    public int StepHoldMilliseconds { get; init; } = 800;
    public int ReverseRetreatMilliseconds { get; init; } = 90;
    public int MaximumReplans { get; init; } = 8;
    public int MaximumSteps { get; init; } = 200;
    public int ObstacleInflationRadius { get; init; } = 1;
    public TimeSpan StallWindow { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaximumSampleGap { get; init; } = TimeSpan.FromMilliseconds(200);
    public double MadThreshold { get; init; } = 0.5;
    public double OpticalFlowThresholdPixels { get; init; } = 0.5;
    public IReadOnlyDictionary<(int DeltaCol, int DeltaRow), string> DirectionKeys { get; init; } =
        new Dictionary<(int, int), string> { [(0, -1)] = "W", [(1, 0)] = "D", [(0, 1)] = "S", [(-1, 0)] = "A" };
}

public enum LiveCacheNavigationStatus
{
    Completed, StartPositionMismatch, PositionUnknown, ScopeMismatch, NoPath, InputDenied,
    ProtectedStall, UnsafeRetreat, RetreatUnverified, ReplanLimit, StepLimit, ProgressUnverified,
}

public sealed record LiveCacheNavigationResult(LiveCacheNavigationStatus Status,
    GridCell? FinalCell, int Steps, int Replans, int Stalls, IReadOnlyList<GridCell> VisitedCells, string? Detail)
{
    public bool Success => Status == LiveCacheNavigationStatus.Completed;
}

public readonly record struct NavigationMotion(double MeanAbsoluteDifference, double MeanOpticalFlowPixels)
{
    public bool IsBelow(double madThreshold, double opticalFlowThreshold) =>
        MeanAbsoluteDifference < madThreshold && MeanOpticalFlowPixels < opticalFlowThreshold;
}

/// <summary>Bounded closed-loop cardinal 2.5D A*. Never constructs live capture or hardware dependencies.</summary>
public sealed class LiveCacheNavExecutor
{
    private readonly NavigationTopology _topology;
    private readonly NavigationPlanner _planner;
    private readonly DynamicObstacleStore _obstacles;
    private readonly ILiveCacheNavigationIo _io;
    private readonly LiveCacheNavigationOptions _options;

    public LiveCacheNavExecutor(NavigationTopology topology, DynamicObstacleStore obstacles,
        ILiveCacheNavigationIo io, LiveCacheNavigationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(obstacles);
        ArgumentNullException.ThrowIfNull(io);
        _topology = topology;
        _obstacles = obstacles;
        _io = io;
        _options = options ?? new();
        ValidateOptions(_options);
        _options = _options with { DirectionKeys = new Dictionary<(int, int), string>(_options.DirectionKeys) };
        _planner = new NavigationPlanner(topology, obstacles);
    }

    public async Task<LiveCacheNavigationResult> NavigateAsync(GridCell start, GridCell goal,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var position = await _io.LocateAsync(cancellationToken).ConfigureAwait(false);
        var visited = new List<GridCell>();
        int steps = 0, replans = 0, stalls = 0;
        GridCell? last = position?.Cell;
        LiveCacheNavigationResult Stop(LiveCacheNavigationStatus status, string? detail = null) =>
            new(status, last, steps, replans, stalls, visited.AsReadOnly(), detail);
        if (position is null || string.IsNullOrWhiteSpace(position.Evidence)) return Stop(LiveCacheNavigationStatus.PositionUnknown);
        if (position.Scope != _topology.Scope) return Stop(LiveCacheNavigationStatus.ScopeMismatch);
        if (position.Cell != start) return Stop(LiveCacheNavigationStatus.StartPositionMismatch);
        var current = start;
        visited.Add(current);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = _planner.FindPath(current, goal, cancellationToken);
            if (!path.Success) return Stop(LiveCacheNavigationStatus.NoPath, path.Status.ToString());
            if (current == goal) return Stop(LiveCacheNavigationStatus.Completed);
            if (steps >= _options.MaximumSteps) return Stop(LiveCacheNavigationStatus.StepLimit);
            var edge = path.Edges[0];
            var delta = (edge.To.Col - current.Col, edge.To.Row - current.Row);
            var moved = await _io.MoveAsync(edge, _options.DirectionKeys[delta], _options.StepHoldMilliseconds, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            steps++;
            if (moved.Scope != _topology.Scope) { last = null; return Stop(LiveCacheNavigationStatus.ScopeMismatch); }
            if (!moved.InputAccepted) return Stop(LiveCacheNavigationStatus.InputDenied, moved.Evidence);
            last = moved.ConfirmedCell;
            if (last is null || string.IsNullOrWhiteSpace(moved.Evidence)) return Stop(LiveCacheNavigationStatus.PositionUnknown);
            if (last == edge.To)
            {
                current = edge.To;
                visited.Add(current);
                continue;
            }
            if (last != current) return Stop(LiveCacheNavigationStatus.ProgressUnverified, "Unexpected endpoint; never assume skipped cells were safe.");
            if (!HasSustainedStall(moved.Motion, _options, TimeSpan.FromMilliseconds(_options.StepHoldMilliseconds)))
                return Stop(LiveCacheNavigationStatus.ProgressUnverified, "No sustained active-input stall or confirmed adjacent-cell progress.");
            stalls++;
            var update = _obstacles.RecordObstacle(_topology, edge.To, _options.ObstacleInflationRadius,
                "low_motion_stall", confirmedFreeCell: current);
            if (update.AddedCells + update.UpdatedCells == 0) return Stop(LiveCacheNavigationStatus.ProtectedStall, "Protected stair contact was not persisted.");
            // Never back blindly off a cliff or reverse a one-way stair. Retreat is a short pulse towards
            // an existing same-layer ground edge; endpoint must remain the confirmed start or that neighbor.
            var reverseCell = new GridCell(current.Col - delta.Item1, current.Row - delta.Item2);
            var reverse = _topology.GetEdges(current).FirstOrDefault(e => e.To == reverseCell && e.Kind == NavigationEdgeKind.Ground);
            if (reverse is null || _obstacles.GetBlockedCells(_topology).Contains(reverseCell)) return Stop(LiveCacheNavigationStatus.UnsafeRetreat);
            var retreat = await _io.MoveAsync(reverse, _options.DirectionKeys[(-delta.Item1, -delta.Item2)],
                _options.ReverseRetreatMilliseconds, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            last = retreat.ConfirmedCell;
            if (!retreat.InputAccepted || retreat.Scope != _topology.Scope || string.IsNullOrWhiteSpace(retreat.Evidence) ||
                (last != current && last != reverseCell)) return Stop(LiveCacheNavigationStatus.RetreatUnverified);
            current = last.Value;
            if (visited[^1] != current) visited.Add(current);
            if (replans >= _options.MaximumReplans) return Stop(LiveCacheNavigationStatus.ReplanLimit);
            replans++;
        }
    }

    public static bool HasSustainedStall(IReadOnlyList<NavigationMotionSample> samples,
        LiveCacheNavigationOptions options, TimeSpan movementDuration)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(options);
        if (movementDuration <= TimeSpan.Zero || !double.IsFinite(options.MadThreshold) || options.MadThreshold <= 0 ||
            !double.IsFinite(options.OpticalFlowThresholdPixels) || options.OpticalFlowThresholdPixels <= 0 ||
            options.StallWindow <= TimeSpan.Zero || options.MaximumSampleGap <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(movementDuration));
        TimeSpan? lowSince = null;
        TimeSpan? previous = null;
        foreach (var sample in samples)
        {
            if (sample is null || sample.Elapsed < TimeSpan.Zero || sample.Elapsed > movementDuration ||
                (previous is { } p && sample.Elapsed <= p) ||
                !double.IsFinite(sample.MeanAbsoluteDifference) || sample.MeanAbsoluteDifference < 0 ||
                !double.IsFinite(sample.MeanOpticalFlowPixels) || sample.MeanOpticalFlowPixels < 0)
                throw new ArgumentException("Invalid or non-monotonic movement-motion evidence.", nameof(samples));
            if (previous is { } prior && sample.Elapsed - prior > options.MaximumSampleGap) lowSince = null;
            bool low = sample.MeanAbsoluteDifference < options.MadThreshold && sample.MeanOpticalFlowPixels < options.OpticalFlowThresholdPixels;
            if (low)
            {
                lowSince ??= sample.Elapsed;
            }
            else lowSince = null;
            previous = sample.Elapsed;
        }
        return lowSince is { } since && previous is { } end && end - since > options.StallWindow;
    }

    /// <summary>Motion is measured in a fixed 320x180 grayscale ROI; flow thresholds use that pixel scale.</summary>
    public static NavigationMotion MeasureMotion(Mat before, Mat after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (before.Empty() || after.Empty() || before.Size() != after.Size()) throw new ArgumentException("Motion frame sizes differ or are empty.");
        using var a = Gray(before); using var b = Gray(after); using var diff = new Mat();
        Cv2.Absdiff(a, b, diff);
        using var flow = new Mat();
        Cv2.CalcOpticalFlowFarneback(a, b, flow, 0.5, 3, 15, 3, 5, 1.2, OpticalFlowFlags.None);
        Cv2.Split(flow, out Mat[] channels);
        try
        {
            using var magnitude = new Mat();
            Cv2.Magnitude(channels[0], channels[1], magnitude);
            return new(Cv2.Mean(diff).Val0, Cv2.Mean(magnitude).Val0);
        }
        finally { foreach (var channel in channels) channel.Dispose(); }
    }

    private static Mat Gray(Mat input)
    {
        using var small = new Mat();
        Cv2.Resize(input, small, new Size(320, 180), 0, 0, InterpolationFlags.Area);
        var gray = new Mat();
        if (small.Channels() == 1) small.CopyTo(gray);
        else Cv2.CvtColor(small, gray, small.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static void ValidateOptions(LiveCacheNavigationOptions o)
    {
        if (o.StepHoldMilliseconds is < 25 or > 2000 || o.ReverseRetreatMilliseconds is < 25 or > 500 ||
            o.MaximumReplans < 0 || o.MaximumSteps < 1 || o.ObstacleInflationRadius is < 0 or > 8 ||
            o.StallWindow < TimeSpan.FromMilliseconds(500) || o.MaximumSampleGap <= TimeSpan.Zero ||
            o.MaximumSampleGap > o.StallWindow || !double.IsFinite(o.MadThreshold) || o.MadThreshold <= 0 ||
            !double.IsFinite(o.OpticalFlowThresholdPixels) || o.OpticalFlowThresholdPixels <= 0 || o.DirectionKeys is null)
            throw new ArgumentOutOfRangeException(nameof(o));
        foreach (var d in new[] { (0, -1), (1, 0), (0, 1), (-1, 0) })
            if (!o.DirectionKeys.TryGetValue(d, out var key) || key is not ("W" or "A" or "S" or "D"))
                throw new ArgumentException("Four cardinal WASD mappings are required.", nameof(o));
        if (o.DirectionKeys.Values.Distinct().Count() != 4) throw new ArgumentException("Movement keys must be distinct.", nameof(o));
    }
}
