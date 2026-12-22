using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Primitives;

public interface IMapUiPrimitives
{
    Task EnsureMapOpenAsync(CancellationToken stop);
    Task EnsureRegionOverlayEnabledAsync(CancellationToken stop);
    Task EnsureMaxZoomAsync(CancellationToken stop);
    Task ParkCursorNeutralAsync(CancellationToken stop);
    Task MoveToBottomLeftAsync(CancellationToken stop);
    Task<Mat> ReadMapAsync(CancellationToken stop);
    Task DragAsync(double dx, double dy, CancellationToken stop);
}

// One instance per automation run. All gestures use the host's evidence and lease checks.
public sealed class MapUiPrimitives(MapCaptureAdapter capture, MapScannerInput input,
    System.Drawing.Size client, MapScannerConfig scan, TimeProvider clock, VisionThresholds? thresholds = null) : IMapUiPrimitives
{
    private static readonly ClientPoint MapCenterZoomPoint = new(0.50, 0.45);
    private static readonly ClientPoint NeutralCursorParkPoint = new(0.50, 0.015);
    private const double MaxZoomConfirmedThreshold = 0.94;

    private readonly VisionThresholds _thresholds = thresholds ?? VisionThresholds.Empty;
    private long _since;

    private Task WaitAsync(int ms, CancellationToken stop) => Task.Delay(TimeSpan.FromMilliseconds(ms), clock, stop);

    public async Task EnsureMapOpenAsync(CancellationToken stop)
    {
        input.Opening = true;
        try
        {
            await input.WaitForMouseSettledAsync(900, stop).ConfigureAwait(false);
            using var first = await capture.ReadSettledAsync(stop, allowWorld: true).ConfigureAwait(false);
            if (capture.Scene == SceneState.WorldPlayable)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try { await input.OpenAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    using var opened = await capture.ReadSettledAsync(stop).ConfigureAwait(false);
                }
                _since = clock.GetTimestamp();
                await WaitAsync(450, stop).ConfigureAwait(false);
            }
            using var map = await ReadMapAsync(stop).ConfigureAwait(false);
            await WaitAsync(150, stop).ConfigureAwait(false);
            using var stable = await ReadMapAsync(stop).ConfigureAwait(false);
        }
        finally { input.Opening = false; }
    }

    public async Task EnsureRegionOverlayEnabledAsync(CancellationToken stop)
    {
        using var initial = await ReadMapAsync(stop).ConfigureAwait(false);
        if (capture.HasGrid)
            return;

        for (int attempt = 0; attempt < 4; attempt++)
        {
            stop.ThrowIfCancellationRequested();
            // If a stray mouse bump accidentally closed the map back to World HUD, reopen M before retrying.
            if (capture.Scene == SceneState.WorldPlayable)
            {
                await EnsureMapOpenAsync(stop).ConfigureAwait(false);
                if (capture.HasGrid)
                    return;
            }

            try
            {
                await input.ClickAsync(SceneStateDetector.GridToggle, client, scan.ClickHoverMs, stop).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (attempt < 3)
            {
                await WaitAsync(120, stop).ConfigureAwait(false);
                continue;
            }

            _since = clock.GetTimestamp();
            for (int poll = 0; poll < 5; poll++)
            {
                await WaitAsync(120, stop).ConfigureAwait(false);
                using var frame = await capture.ReadSettledAsync(stop, allowWorld: true, since: _since).ConfigureAwait(false);
                if (capture.HasGrid)
                    return;
                if (capture.Scene == SceneState.WorldPlayable)
                    break;
            }
        }

        throw new InvalidOperationException("MapGridUnavailable");
    }

    public async Task EnsureMaxZoomAsync(CancellationToken stop)
    {
        using var first = await ReadMapAsync(stop).ConfigureAwait(false);
        double? initialZoom = MapZoomReader.EstimateZoomFraction(first, _thresholds);
        if (initialZoom is >= MaxZoomConfirmedThreshold)
            return;

        // Prefer mouse-wheel zoom over the large map area: immune to small cursor nudges
        // and verified visually via MapZoomReader instead of blind '+' button clicking.
        bool wheelEffective = false;
        double bestZoom = initialZoom ?? -1.0;
        for (int notch = 0; notch < 12; notch++)
        {
            stop.ThrowIfCancellationRequested();
            bool delivered = await input.ScrollWheelAsync(MapCenterZoomPoint, 1, stop).ConfigureAwait(false);
            if (!delivered)
                break;

            _since = clock.GetTimestamp();
            await WaitAsync(90, stop).ConfigureAwait(false);
            using var frame = await ReadMapAsync(stop).ConfigureAwait(false);
            double? updated = MapZoomReader.EstimateZoomFraction(frame, _thresholds);
            if (updated.HasValue)
            {
                if (updated.Value > bestZoom + 0.02)
                    wheelEffective = true;
                bestZoom = Math.Max(bestZoom, updated.Value);
                if (updated.Value >= MaxZoomConfirmedThreshold)
                {
                    await WaitAsync(180, stop).ConfigureAwait(false);
                    return;
                }
            }
            if (notch >= 1 && !wheelEffective)
                break;
        }

        // Fallback: hardened '+' button clicks with early exit on slider confirmation or stationary map.
        using var previous = MapUIInspector.CropSafeMap(first);
        int unchanged = 0;
        int clicks = Math.Max(12, scan.TargetZoomClicks + 2);
        for (int i = 0; i < clicks; i++)
        {
            stop.ThrowIfCancellationRequested();
            await input.ClickAsync(MapUIInspector.ZoomPlus, client, scan.ClickHoverMs, stop).ConfigureAwait(false);
            _since = clock.GetTimestamp();
            await WaitAsync(220, stop).ConfigureAwait(false);
            using var frame = await ReadMapAsync(stop).ConfigureAwait(false);
            double? updated = MapZoomReader.EstimateZoomFraction(frame, _thresholds);
            if (updated is >= MaxZoomConfirmedThreshold)
            {
                await WaitAsync(180, stop).ConfigureAwait(false);
                return;
            }
            using var current = MapUIInspector.CropSafeMap(frame);
            unchanged = Stationary(previous, current) ? unchanged + 1 : 0;
            if (unchanged >= 2)
                return;
            current.CopyTo(previous);
        }

        throw new InvalidOperationException("MapMaxZoomUnconfirmed");
    }

    public Task ParkCursorNeutralAsync(CancellationToken stop) =>
        input.ParkCursorAsync(NeutralCursorParkPoint, stop);

    public async Task MoveToBottomLeftAsync(CancellationToken stop)
    {
        using var first = await ReadMapAsync(stop).ConfigureAwait(false);
        using var previous = MapUIInspector.CropSafeMap(first);
        await SeekAsync(0, -.42).ConfigureAwait(false);
        await SeekAsync(.55, 0).ConfigureAwait(false);

        async Task SeekAsync(double dx, double dy)
        {
            int stalls = 0;
            for (int i = 0; i < scan.CornerSeekMaxSteps; i++)
            {
                await DragAsync(dx, dy, stop).ConfigureAwait(false);
                using var frame = await ReadMapAsync(stop).ConfigureAwait(false);
                using var current = MapUIInspector.CropSafeMap(frame);
                stalls = Stationary(previous, current) ? stalls + 1 : 0;
                current.CopyTo(previous);
                if (stalls >= Math.Max(2, scan.StallConfirmSteps))
                    return;
            }
            throw new InvalidOperationException("MapCornerNotFound");
        }
    }

    private bool Stationary(Mat previous, Mat current)
    {
        if (!MapUIInspector.IsStalled(previous, current, scan.StallMadThreshold)) return false;
        var area = MapUIInspector.MotionArea(current.Size());
        using var before = new Mat(previous, area);
        using var after = new Mat(current, area);
        using var gray = new Mat();
        Cv2.CvtColor(before, gray, ColorConversionCodes.BGR2GRAY);
        var points = Cv2.GoodFeaturesToTrack(gray, 120, .025, 12, null!, 3, false, .04);
        if (points.Length < 4) return false;
        using var delta = new Mat();
        Cv2.Absdiff(before, after, delta);
        int same = 0;
        foreach (var point in points)
        {
            var box = new Rect((int)point.X - 3, (int)point.Y - 3, 7, 7) & area;
            using var patch = new Mat(delta, box);
            var mean = Cv2.Mean(patch);
            if ((mean.Val0 + mean.Val1 + mean.Val2) / 3 <= scan.StallMadThreshold + 4) same++;
        }
        return same >= points.Length * .65;
    }

    public Task<Mat> ReadMapAsync(CancellationToken stop) => capture.ReadSettledAsync(stop, since: _since);

    public async Task DragAsync(double dx, double dy, CancellationToken stop)
    {
        await input.DragAsync(dx, dy, stop).ConfigureAwait(false);
        _since = clock.GetTimestamp();
        await WaitAsync(scan.PostMoveSettleMs, stop).ConfigureAwait(false);
    }
}
