using BetterPetitPlanet.Core.Config;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class MapLocalizationReplayTest
{

    private sealed class RecordingMapInput : INavInput
    {
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport { get; } = new(0, 0, 2560, 1440, 144, 1);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public List<(KeyMask Keys, TimeSpan Duration, InputMode Mode)> Holds { get; } = [];
        public List<(Uv Target, int Detents, InputMode Mode)> Scrolls { get; } = [];
        public List<Uv> Clicks { get; } = [];

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
            ValueTask.FromResult<IAsyncDisposable>(new NoopDispose());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) { Holds.Add((keys, duration, Mode)); return Task.CompletedTask; }
        public Task ClickAsync(Uv target, CancellationToken ct) { Clicks.Add(target); return Task.CompletedTask; }
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) { Scrolls.Add((target, detents, Mode)); return Task.CompletedTask; }
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => Task.FromResult(0);
        public Task ReleaseAsync() => Task.CompletedTask;
        private sealed class NoopDispose : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class StubIslandGrid : INavGridProvider
    {
        public MapMetadata Metadata { get; }
        public StubIslandGrid(bool supportsMapUi = true, ImmutableArray<Anchor>? landmarks = null)
        {
            Metadata = new MapMetadata(
                new MapKey("island-cn", "phase0"),
                new GridSpec(208, 192, 0.6, 0.6, 0),
                new Atlas("live_stitched_square", "sha-phase0", 32.0, new GridPoint(0, 0), 0),
                new Anchor("entrance", new GridPoint(8, 7), 0, 0, 0, 0.45),
                landmarks ?? ImmutableArray<Anchor>.Empty,
                SupportsMapUi: supportsMapUi,
                SupportsRescue: true);
        }

        public IEnumerable<NavCell> Cells => [];
        public bool TryGet(CellId id, out NavCell cell)
        {
            cell = new NavCell(id, 0, Region.OpenArea, Surface.Clear, 1.0, 0, null, null, null);
            return id.Col is >= 0 and < 208 && id.Row is >= 0 and < 192 && id.Layer == 0;
        }
        public ImmutableArray<NavCell> At(int col, int row) =>
            TryGet(new CellId(col, row, 0), out var c) ? [c] : ImmutableArray<NavCell>.Empty;
        public ImmutableArray<NavEdge> EdgesFrom(CellId from) => ImmutableArray<NavEdge>.Empty;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CnNameplateDetector_FindsOutlinedGlyphsOnBrightSand(bool isMaxZoom)
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(205, 225, 238));
        var detector = new CnNameplateDetector();
        Assert.Equal(NameplateState.NotFound, detector.Detect(frame, isMaxZoom).State);

        // Four outlined 日 glyphs. Both the glyphs and the sand pass the cream BGR threshold.
        for (int i = 0; i < 4; i++)
        {
            int x = 700 + i * 24;
            Cv2.Rectangle(frame, new Rect(x - 4, 396, 25, 29), new Scalar(55, 70, 85), -1);
            var cream = new Scalar(215, 230, 232);
            Cv2.Rectangle(frame, new Rect(x, 400, 17, 21), cream, 2);
            Cv2.Line(frame, new Point(x, 410), new Point(x + 16, 410), cream, 2);
        }

        var detection = detector.Detect(frame, isMaxZoom);
        Assert.Equal(NameplateState.InView, detection.State);
        Assert.NotEqual(NameplateState.InView, new CnNameplateDetector(color: NameplateColor.Blue).Detect(frame, isMaxZoom).State);
        Assert.InRange(detection.LabelCenter.X * frame.Width, 743, 746);
        Assert.InRange(detection.LabelCenter.Y * frame.Height, 409, 412);
        Assert.InRange(detection.Anchor.Y * frame.Height, 456, 459);
    }

    [Fact]
    public void CnNameplateDetector_RejectsBlueTextAndSandBetweenStrokes()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(205, 225, 238));
        var origin = new Point(800, 480);
        Cv2.PutText(frame, "TEST", origin, HersheyFonts.HersheySimplex, 1, new Scalar(40, 40, 40), 7);
        Cv2.PutText(frame, "TEST", origin, HersheyFonts.HersheySimplex, 1, new Scalar(255, 151, 64), 2);
        Assert.Equal(NameplateState.NotFound, new CnNameplateDetector().Detect(frame, isMaxZoom: false).State);
    }

    [Fact]
    public async Task MaxRecovery_FirstPointerAfterBlindPanStaysOnMinEdge()
    {
        var input = new RecordingMapInput();
        using var localizer = new TwoStageMapLocalizer(input, new EdgeFrames(null, 0.20, null, null, null),
            new(), new(), new(), _ => null, (_, _) => null, delayAsync: (_, _) => Task.CompletedTask);

        var hit = await localizer.AcquireAndFineCenterAtMaxAsync(new StubIslandGrid().Metadata.Key,
            new Uv(0.2, 0.4), true, default);

        Assert.Null(hit);
        Assert.Equal(new[] { KeyMask.A, KeyMask.A, KeyMask.A, KeyMask.A }, input.Holds.Select(h => h.Keys));
    }

    [Fact]
    public async Task MaxRecovery_PointerMovementRestartsStallCountWithoutExtendingBudget()
    {
        var input = new RecordingMapInput();
        using var localizer = new TwoStageMapLocalizer(input, new EdgeFrames(0.2, 0.2, 0.24, 0.24, 0.2, 0.2, 0.24),
            new(), new(), new(), _ => null, (_, _) => null, delayAsync: (_, _) => Task.CompletedTask);

        var hit = await localizer.AcquireAndFineCenterAtMaxAsync(new StubIslandGrid().Metadata.Key,
            new Uv(0.2, 0.4), true, default);

        Assert.Null(hit);
        Assert.Equal(6, input.Holds.Count);
        Assert.Equal(KeyMask.W | KeyMask.A, input.Holds[2].Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MaxRecovery_StalledPointerStopsAfterTwoUnchangedObservations(bool canFallback)
    {
        var input = new RecordingMapInput();
        using var localizer = new TwoStageMapLocalizer(input, new EdgeFrames(0.2, 0.201, 0.2),
            new(), new(), new(), _ => null, (_, _) => null, delayAsync: (_, _) => Task.CompletedTask);

        var task = localizer.AcquireAndFineCenterAtMaxAsync(new StubIslandGrid().Metadata.Key,
            new Uv(0.2, 0.4), canFallback, default);
        if (canFallback) Assert.Null(await task);
        else
        {
            var error = await Assert.ThrowsAsync<LocalizationException>(() => task);
            Assert.Equal(LocalizationFailure.NameplateNotFound, error.Failure);
            Assert.False(TwoStageMapLocalizer.CanDefer(FixReason.Recovery, error));
        }
        Assert.Equal(new[] { KeyMask.A, KeyMask.A }, input.Holds.Select(h => h.Keys));
    }

    private sealed class EdgeFrames(params double?[] heights) : ICaptureFrameSource
    {
        private int _index;

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            if (_index == heights.Length) return ValueTask.FromResult<CapturedFrame?>(null);
            var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(35, 95, 45));
            if (heights[_index++] is double height)
            {
                int y = (int)Math.Round(frame.Height * height);
                Point[] triangle = [new(10, y), new(26, y - 9), new(26, y + 9)];
                Cv2.FillPoly(frame, [triangle], new Scalar(218, 231, 235));
            }
            var viewport = new NormalizedViewport(0, 0, frame.Width, frame.Height, 144, 1);
            return ValueTask.FromResult<CapturedFrame?>(new(frame, viewport, _index, _index, "edge"));
        }
    }

    [Fact]
    public void ClampedMin_PansOnlyAlongConfirmedEdgeOnFirstMaxMiss()
    {
        var safe = new TwoStageMapLocalizerOptions().MinSafeBox;
        var direction = new Uv(-0.916, -0.401);
        Assert.Equal(new Uv(direction.X, 0), TwoStageMapLocalizer.ConstrainEdgePan(new Uv(0.198, 0.381), direction, safe));
        Assert.Equal(direction, TwoStageMapLocalizer.ConstrainEdgePan(new Uv(0.2, 0.26), direction, safe));
        Assert.Equal(new Uv(0, direction.Y), TwoStageMapLocalizer.ConstrainEdgePan(new Uv(0.5, 0.26), direction, safe));
    }

    [Fact]
    public void CnNameplateDetector_ClassifiesAdjacentEdgeTriangleAsOffScreen_NotInView()
    {
        using var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(35, 95, 45));
        var cream = new Scalar(216, 230, 233);
        var outline = new Scalar(35, 45, 40);
        for (int i = 0; i < 4; i++)
        {
            int x = 980 + i * 36;
            Cv2.Rectangle(frame, new Rect(x - 4, 996, 30, 34), outline, -1);
            Cv2.Rectangle(frame, new Rect(x, 1000, 22, 26), cream, 2);
            Cv2.Line(frame, new Point(x, 1013), new Point(x + 21, 1013), cream, 2);
        }

        // Solid downward off-screen cream triangle directly below the label (like South dock edge).
        var tri = new[] { new Point(1038, 1042), new Point(1058, 1042), new Point(1048, 1056) };
        Cv2.FillPoly(frame, [tri], cream);

        var det = new CnNameplateDetector().Detect(frame, isMaxZoom: false);
        Assert.Equal(NameplateState.OffScreen, det.State);
        Assert.NotNull(det.OffScreenDirection);
        Assert.Equal(1, det.OffScreenDirection!.Value.Y);
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData(0, 1)]
    [InlineData(-1, 0)]
    [InlineData(1, 0)]
    public void CnNameplateDetector_DetectsDarkOutlinedOffScreenTriangleOnPureWhiteSnow(int dx, int dy)
    {
        // Pure bright snow background matching winter daylight (BGR >= 245) — External cream contour merges everything.
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(246, 250, 252));
        var cream = new Scalar(240, 245, 248);
        var outline = new Scalar(70, 75, 80);
        // Place the nameplate near the corresponding screen edge where the game pins off-screen indicators.
        int baseX = dx < 0 ? 120 : dx > 0 ? 1680 : 900;
        int baseY = dy < 0 ? 160 : dy > 0 ? 730 : 420;
        for (int i = 0; i < 4; i++)
        {
            int x = baseX + i * 24;
            Cv2.Rectangle(frame, new Rect(x - 3, baseY - 3, 24, 27), outline, -1);
            Cv2.Rectangle(frame, new Rect(x, baseY, 18, 21), cream, 2);
            Cv2.Line(frame, new Point(x, baseY + 10), new Point(x + 17, baseY + 10), cream, 2);
        }

        int cx = baseX + 45;
        int cy = baseY + 10;
        Point[] tri = (dx, dy) switch
        {
            (0, -1) => [new(cx, baseY - 22), new(cx - 8, baseY - 11), new(cx + 8, baseY - 11)],
            (0, 1) => [new(cx, baseY + 44), new(cx - 8, baseY + 33), new(cx + 8, baseY + 33)],
            (-1, 0) => [new(baseX - 28, cy), new(baseX - 17, cy - 7), new(baseX - 17, cy + 7)],
            _ => [new(baseX + 118, cy), new(baseX + 107, cy - 7), new(baseX + 107, cy + 7)]
        };
        Cv2.FillPoly(frame, [tri], cream);
        Cv2.Polylines(frame, [tri], isClosed: true, outline, thickness: 2);

        var det = new CnNameplateDetector().Detect(frame, isMaxZoom: true);
        Assert.Equal(NameplateState.OffScreen, det.State);
        Assert.NotNull(det.OffScreenDirection);
        Assert.Equal(dx, det.OffScreenDirection!.Value.X);
        Assert.Equal(dy, det.OffScreenDirection!.Value.Y);
    }

    [Fact]
    public void CnNameplateDetector_KeepsCleanInViewNameplateOnWhiteSnow()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(246, 250, 252));
        var cream = new Scalar(240, 245, 248);
        var outline = new Scalar(70, 75, 80);
        int baseX = 900;
        int baseY = 200;
        for (int i = 0; i < 4; i++)
        {
            int x = baseX + i * 24;
            Cv2.Rectangle(frame, new Rect(x - 3, baseY - 3, 24, 27), outline, -1);
            Cv2.Rectangle(frame, new Rect(x, baseY, 18, 21), cream, 2);
            Cv2.Line(frame, new Point(x, baseY + 10), new Point(x + 17, baseY + 10), cream, 2);
        }

        // Colored avatar/orange cone below nameplate must NOT be confused with a cream off-screen arrow.
        var orangeTri = new[] { new Point(baseX + 45, baseY + 30), new Point(baseX + 35, baseY + 42), new Point(baseX + 55, baseY + 42) };
        Cv2.FillPoly(frame, [orangeTri], new Scalar(80, 165, 245));
        Cv2.Polylines(frame, [orangeTri], isClosed: true, outline, thickness: 2);

        var det = new CnNameplateDetector().Detect(frame, isMaxZoom: true);
        Assert.Equal(NameplateState.InView, det.State);
    }

    [Fact]
    public void CnNameplateDetector_FindsOutlinedNameplateOnSnowEvenWhenStrayBrightBlobExists()
    {
        // Bright snow covers the right half (giant component), while a stray un-outlined cream blob sits on dark grass.
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(35, 95, 45));
        // Giant snow area on the right half
        Cv2.Rectangle(frame, new Rect(600, 80, 1200, 700), new Scalar(245, 250, 252), -1);
        // Stray un-outlined cream blob on the left half (would short-circuit old Pass 0 if results.Count > 0)
        Cv2.Rectangle(frame, new Rect(220, 420, 90, 18), new Scalar(235, 240, 242), 2);
        Cv2.Line(frame, new Point(220, 429), new Point(308, 429), new Scalar(235, 240, 242), 2);

        // Real dark-outlined player nameplate sitting on top of the bright snow
        var cream = new Scalar(238, 244, 246);
        var outline = new Scalar(60, 68, 75);
        int baseX = 900, baseY = 240;
        for (int i = 0; i < 4; i++)
        {
            int x = baseX + i * 24;
            Cv2.Rectangle(frame, new Rect(x - 3, baseY - 3, 24, 27), outline, -1);
            Cv2.Rectangle(frame, new Rect(x, baseY, 18, 21), cream, 2);
            Cv2.Line(frame, new Point(x, baseY + 10), new Point(x + 17, baseY + 10), cream, 2);
        }

        var det = new CnNameplateDetector().Detect(frame, isMaxZoom: false);
        Assert.Equal(NameplateState.InView, det.State);
        Assert.InRange(det.LabelCenter.X * frame.Width, baseX, baseX + 105);
        Assert.InRange(det.LabelCenter.Y * frame.Height, baseY - 5, baseY + 26);
    }

    [Fact]
    public void CnNameplateDetector_DetectsLeftEdgeCreamTriangle_LeftOfZoomSlider()
    {
        using var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(35, 95, 45));
        var cream = new Scalar(218, 231, 235);
        // Solid left-pointing triangle at x~0.007, y~0.35 (left of the zoom slider track).
        var tri = new[] { new Point(10, 504), new Point(26, 495), new Point(26, 513) };
        Cv2.FillPoly(frame, [tri], cream);

        var det = new CnNameplateDetector().Detect(frame, isMaxZoom: true);
        Assert.Equal(NameplateState.OffScreen, det.State);
        Assert.NotNull(det.OffScreenDirection);
        Assert.True(det.OffScreenDirection!.Value.X < -0.5);
    }

    [Fact]
    public void ComputePanHoldMs_StaysWithinCalibratedViewportBoundsAndDamps()
    {
        // Max zoom vertical: gain=190ms/UV, floor=20ms, cap=110ms.
        Assert.Equal(20, TwoStageMapLocalizer.ComputePanHoldMs(0.05, isVertical: true, isMaxZoom: true));
        Assert.Equal(57, TwoStageMapLocalizer.ComputePanHoldMs(0.30, isVertical: true, isMaxZoom: true));
        Assert.Equal(110, TwoStageMapLocalizer.ComputePanHoldMs(0.80, isVertical: true, isMaxZoom: true));
        Assert.Equal(28, TwoStageMapLocalizer.ComputePanHoldMs(0.30, isVertical: true, isMaxZoom: true, damping: 0.5));

        // Max zoom horizontal: gain=280ms/UV, cap=110ms.
        Assert.Equal(84, TwoStageMapLocalizer.ComputePanHoldMs(0.30, isVertical: false, isMaxZoom: true));
        Assert.Equal(42, TwoStageMapLocalizer.ComputePanHoldMs(0.30, isVertical: false, isMaxZoom: true, damping: 0.5));

        // Min zoom vertical: gain=230ms/UV, cap=140ms.
        Assert.Equal(69, TwoStageMapLocalizer.ComputePanHoldMs(0.30, isVertical: true, isMaxZoom: false));
        Assert.Equal(140, TwoStageMapLocalizer.ComputePanHoldMs(0.90, isVertical: true, isMaxZoom: false));
    }

    [Fact]
    public async Task MaxRecovery_CoupledVerticalReversalHalvesHoldsAndAcceptsUsableInView()
    {
        var input = new RecordingMapInput();
        var frames = new SequenceFrames(
            // 0: OffScreen top (W) -> 110ms
            CreateLabelFrame(labelY: 160, offScreenDirY: -1),
            // 1: InView below usable ROI (anchor.Y ~ 0.705 > 0.68) -> reverses to S with damping=0.5 (~25ms), recoveryPanMs=55ms
            CreateLabelFrame(labelY: 940, offScreenDirY: 0),
            // 2: OffScreen top (W) again -> reverses against S -> recoveryPanMs halves to 30ms
            CreateLabelFrame(labelY: 160, offScreenDirY: -1),
            // 3: InView inside usable center ROI (anchor.Y ~ 0.593, outside MaxSafeBox 0.58) -> accepted immediately
            CreateLabelFrame(labelY: 778, offScreenDirY: 0));

        using var localizer = new TwoStageMapLocalizer(input, frames,
            new(), new(), new(), _ => null, (_, _) => null, delayAsync: (_, _) => Task.CompletedTask);

        var hit = await localizer.AcquireAndFineCenterAtMaxAsync(new StubIslandGrid().Metadata.Key,
            new Uv(0.5, 0.44), canFallback: true, default);

        Assert.NotNull(hit);
        hit.Value.Frame.Dispose();

        Assert.Equal(3, input.Holds.Count);
        Assert.Equal(KeyMask.W, input.Holds[0].Keys);
        Assert.Equal(110, (int)input.Holds[0].Duration.TotalMilliseconds);

        Assert.Equal(KeyMask.S, input.Holds[1].Keys);
        Assert.InRange(input.Holds[1].Duration.TotalMilliseconds, 20, 35);

        Assert.Equal(KeyMask.W, input.Holds[2].Keys);
        Assert.Equal(30, (int)input.Holds[2].Duration.TotalMilliseconds);
    }

    private static Mat CreateLabelFrame(int labelY, int offScreenDirY)
    {
        var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(35, 95, 45));
        var cream = new Scalar(216, 230, 233);
        var outline = new Scalar(35, 45, 40);
        for (int i = 0; i < 4; i++)
        {
            int x = 1210 + i * 36;
            Cv2.Rectangle(frame, new Rect(x - 4, labelY - 4, 30, 34), outline, -1);
            Cv2.Rectangle(frame, new Rect(x, labelY, 22, 26), cream, 2);
            Cv2.Line(frame, new Point(x, labelY + 13), new Point(x + 21, labelY + 13), cream, 2);
        }

        if (offScreenDirY < 0)
        {
            var tri = new[] { new Point(1268, labelY - 12), new Point(1288, labelY - 12), new Point(1278, labelY - 26) };
            Cv2.FillPoly(frame, [tri], cream);
        }
        else if (offScreenDirY > 0)
        {
            var tri = new[] { new Point(1268, labelY + 42), new Point(1288, labelY + 42), new Point(1278, labelY + 56) };
            Cv2.FillPoly(frame, [tri], cream);
        }
        return frame;
    }

    private sealed class SequenceFrames(params Mat[] mats) : ICaptureFrameSource
    {
        private int _index;

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            if (_index >= mats.Length) return ValueTask.FromResult<CapturedFrame?>(null);
            var frame = mats[_index++];
            var viewport = new NormalizedViewport(0, 0, frame.Width, frame.Height, 144, 1);
            return ValueTask.FromResult<CapturedFrame?>(new(frame, viewport, _index, _index, "seq"));
        }
    }
}
