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
        public List<(KeyMask Keys, InputMode Mode)> Holds { get; } = [];
        public List<(Uv Target, int Detents, InputMode Mode)> Scrolls { get; } = [];
        public List<Uv> Clicks { get; } = [];

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
            ValueTask.FromResult<IAsyncDisposable>(new NoopDispose());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) { Holds.Add((keys, Mode)); return Task.CompletedTask; }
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
}
