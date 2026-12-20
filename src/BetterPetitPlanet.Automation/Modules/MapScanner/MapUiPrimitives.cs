using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public interface IMapUiPrimitives
{
    Task EnsureMapOpenAsync(CancellationToken stop);
    Task EnsureRegionOverlayEnabledAsync(CancellationToken stop);
    Task EnsureMaxZoomAsync(CancellationToken stop);
    Task MoveToBottomLeftAsync(CancellationToken stop);
    Task<Mat> ReadMapAsync(CancellationToken stop);
    Task DragAsync(double dx, double dy, CancellationToken stop);
}

// One instance per automation run. All gestures use the host's evidence and lease checks.
public sealed class MapUiPrimitives(MapCaptureAdapter capture, MapScannerInput input,
    System.Drawing.Size client, MapScannerConfig scan, TimeProvider clock) : IMapUiPrimitives
{
    private long _since;
    private Task WaitAsync(int ms, CancellationToken stop) => Task.Delay(TimeSpan.FromMilliseconds(ms), clock, stop);

    public async Task EnsureMapOpenAsync(CancellationToken stop)
    {
        input.Opening = true;
        try
        {
            using var first = await capture.ReadSettledAsync(stop, allowWorld: true);
            if (capture.Scene == SceneState.WorldPlayable)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try { await input.OpenAsync(timeout.Token); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    using var opened = await capture.ReadSettledAsync(stop);
                }
                _since = clock.GetTimestamp();
                await WaitAsync(450, stop);
            }
            using var map = await ReadMapAsync(stop);
            await WaitAsync(150, stop);
            using var stable = await ReadMapAsync(stop);
        }
        finally { input.Opening = false; }
    }

    public async Task EnsureRegionOverlayEnabledAsync(CancellationToken stop)
    {
        using var before = await ReadMapAsync(stop);
        if (capture.HasGrid) return;
        await input.ClickAsync(SceneStateDetector.GridToggle, client, scan.ClickHoverMs, stop);
        _since = clock.GetTimestamp();
        for (int i = 0; i < 4; i++)
        {
            await WaitAsync(220, stop);
            using var frame = await ReadMapAsync(stop);
            if (capture.HasGrid) return;
        }
        throw new InvalidOperationException("MapGridUnavailable");
    }

    public async Task EnsureMaxZoomAsync(CancellationToken stop)
    {
        using var first = await ReadMapAsync(stop);
        using var previous = MapUIInspector.CropSafeMap(first);
        int unchanged = 0;
        for (int i = 0; i < Math.Max(12, scan.TargetZoomClicks + 2); i++)
        {
            await input.ClickAsync(MapUIInspector.ZoomPlus, client, scan.ClickHoverMs, stop);
            _since = clock.GetTimestamp();
            await WaitAsync(350, stop);
            using var frame = await ReadMapAsync(stop);
            using var current = MapUIInspector.CropSafeMap(frame);
            unchanged = Stationary(previous, current) ? unchanged + 1 : 0;
            if (unchanged >= 2) return;
            current.CopyTo(previous);
        }
        throw new InvalidOperationException("MapMaxZoomUnconfirmed");
    }

    public async Task MoveToBottomLeftAsync(CancellationToken stop)
    {
        using var first = await ReadMapAsync(stop);
        using var previous = MapUIInspector.CropSafeMap(first);
        await SeekAsync(0, -.42);
        await SeekAsync(.55, 0);

        async Task SeekAsync(double dx, double dy)
        {
            int stalls = 0;
            for (int i = 0; i < scan.CornerSeekMaxSteps; i++)
            {
                await DragAsync(dx, dy, stop);
                using var frame = await ReadMapAsync(stop);
                using var current = MapUIInspector.CropSafeMap(frame);
                stalls = Stationary(previous, current) ? stalls + 1 : 0;
                current.CopyTo(previous);
                if (stalls >= Math.Max(2, scan.StallConfirmSteps)) return;
            }
            throw new InvalidOperationException("MapCornerNotFound");
        }
    }

    private bool Stationary(Mat previous, Mat current)
    {
        if (!MapUIInspector.IsStalled(previous, current, scan.StallMadThreshold)) return false;
        // Snow can have a tiny mean difference even during a pan. Require stationary high-contrast
        // details (including grid intersections) in the map interior, away from fixed HUD controls.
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
        await input.DragAsync(dx, dy, stop);
        _since = clock.GetTimestamp();
        await WaitAsync(scan.PostMoveSettleMs, stop);
    }
}
