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

using static BetterPetitPlanet.Test.NavigationV2.NavigationTestData;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class MapLocalizationReplayTest
{

    // Phase 0.2 plaza fixed-viewpoint fixture projection (for offline replay verification).
    private static PerspectiveGridFit Phase02PlazaFixture { get; } = new(
        Col0: 96,
        ColSpan: 16,
        X0InterceptNorm: 0.5,
        X0SlopePerYNorm: 0.0,
        X1InterceptNorm: 1769.635 / 2560.0,
        X1SlopePerYNorm: (0.047695 * 1440.0) / 2560.0,
        Row0: 96,
        Row1: 112,
        Y0Norm: 0.18671,
        Y1Norm: 0.50101);

    [ReplayTheory(nameof(AtlasPath), nameof(Round9))]
    [InlineData("1797292308257.jpg")]
    [InlineData("1797292308461.jpg")]
    public void Round9_EastShore_HasDistinctPeakWithAndWithoutGridCalibration(string name)
    {
        var dir = Round9;
        using var atlas = Cv2.ImRead(AtlasPath);
        using var frame = LoadImage(dir, name);
        using var lines = LoadImage(dir, "1797292308846.jpg");
        var grid = new StubIslandGrid().Metadata;
        var registration = new AtlasRegistration();
        var det = new CnNameplateDetector().Detect(frame, true);
        Assert.Equal(NameplateState.InView, det.State);
        var viewport = new NormalizedViewport(0, 0, frame.Width, frame.Height, 144, 1);
        var projection = AtlasRegistration.BuildAspectNormalizedDefaultProjection(grid.Key, viewport, grid.Atlas!);
        Assert.True(AtlasRegistration.TryCalibrateProjectionFromGridDiff(frame, lines, grid.Key, grid.Atlas!, out var calibrated));
        GridPoint? first = null;
        foreach (var scale in new[] { projection, calibrated! })
        {
            var result = registration.Register(frame, atlas, grid.Atlas!, scale, det.Anchor, det.LabelBox);
            Console.WriteLine($"{name} {scale.ProjectionId} score={result.Score:R} secondPeak={result.Score - result.SecondPeakMargin:R} margin={result.SecondPeakMargin:R} point={result.Point}");
            Assert.True(result.Score >= 0.70);
            Assert.True(result.SecondPeakMargin >= AtlasRegistration.DefaultMinPeakMargin);
            first ??= result.Point;
            Assert.InRange(NavMath.Distance(result.Point.Col - first.Value.Col, result.Point.Row - first.Value.Row), 0, .75);
        }
    }

    [ReplayFact(nameof(Round4))]
    public void Round4_MapAndNameplate_Replay()
    {
        var reader = new MapZoomReader();
        var detector = new CnNameplateDetector();
        foreach (var name in new[] { "after.png" }.Concat(Directory.GetFiles(Path.Combine(Round4, "frames")).Order().Skip(15)))
        {
            using var frame = LoadImage(Round4, name);
            var plate = detector.Detect(frame, false);
            Console.WriteLine($"{Path.GetFileName(name)} open={reader.IsMapOpen(frame)} {reader.Read(frame)} {plate.State} {plate.LabelBox}");
        }
    }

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

    private sealed class PathFrameSource(params string[] paths) : ICaptureFrameSource
    {
        private readonly Queue<string> _queue = new(paths);
        private string _last = paths[^1];
        private int _index;

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            string path = _queue.Count > 0 ? _queue.Dequeue() : _last;
            _last = path;
            Assert.True(File.Exists(path), $"Missing replay screenshot: {path}");
            var mat = Cv2.ImRead(path, ImreadModes.Color);
            Assert.False(mat.Empty(), $"Failed to decode replay screenshot: {path}");
            var vp = new NormalizedViewport(0, 0, mat.Width, mat.Height, 144, 1);
            return ValueTask.FromResult<CapturedFrame?>(new CapturedFrame(mat, vp, _index * 100L, _index * 100L + 15, $"{Path.GetFileName(path)}#{_index++}"));
        }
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

    private static MaxZoomProjection CalibratedCn2KProjection(MapKey map) => new(
        map,
        ViewportWidth: 2560,
        ViewportHeight: 1440,
        ProjectionId: "CN-0.1-max",
        AtlasPixelsPerScreenWidth: 2560.0 * (32.0 / (1440.0 * 0.0225)),
        AtlasPixelsPerScreenHeight: 1440.0 * (32.0 / (1440.0 * 0.0225) / 0.895),
        ScaleYRatio: 1.01);

    private static Mat LoadImage(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        Assert.True(File.Exists(path), $"Missing Phase 0 image: {path}");
        var mat = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(mat.Empty(), $"Unreadable image: {path}");
        return mat;
    }

    [ReplayFact(nameof(Phase01Dir), nameof(Phase02Dir))]
    public void MapZoomReader_ConfirmsMinAndMaxEndpoints_OnRealPhase0Screenshots()
    {
        var reader = new MapZoomReader();

        using var originMin = LoadImage(Phase01Dir, "origin_min.png");
        using var preMin = LoadImage(Phase01Dir, "pre_min.png");
        using var a00Min = LoadImage(Phase02Dir, "a00m.png");
        using var originMax = LoadImage(Phase01Dir, "origin_max.png");
        using var repeatMax = LoadImage(Phase01Dir, "repeat_max.png");
        using var a00Max = LoadImage(Phase02Dir, "a00_max.png");

        var rOriginMin = reader.Read(originMin);
        var rPreMin = reader.Read(preMin);
        var rA00Min = reader.Read(a00Min);
        var rOriginMax = reader.Read(originMax);
        var rRepeatMax = reader.Read(repeatMax);
        var rA00Max = reader.Read(a00Max);

        Assert.Equal(MapZoomEndpoint.Min, rOriginMin.Endpoint);
        Assert.Equal(MapZoomEndpoint.Min, rPreMin.Endpoint);
        Assert.Equal(MapZoomEndpoint.Min, rA00Min.Endpoint);
        Assert.True(MapZoomReader.IsTwoFrameMinConfirmed(rOriginMin.Fraction, rPreMin.Fraction));

        Assert.Equal(MapZoomEndpoint.Max, rOriginMax.Endpoint);
        Assert.Equal(MapZoomEndpoint.Max, rRepeatMax.Endpoint);
        Assert.Equal(MapZoomEndpoint.Max, rA00Max.Endpoint);
        Assert.True(MapZoomReader.IsTwoFrameMaxConfirmed(rOriginMax.Fraction, rRepeatMax.Fraction));
        Assert.False(MapZoomReader.IsTwoFrameMaxConfirmed(rOriginMin.Fraction, rOriginMax.Fraction));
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

    [ReplayFact(nameof(Phase01Dir))]
    public void CnNameplateDetector_IgnoresBrightMapIconNearOrangeMarker()
    {
        using var frame = LoadImage(Phase01Dir, "origin_min.png");
        Cv2.Rectangle(frame, new Rect(1240, 580, 78, 37), new Scalar(190, 235, 240), 2);
        Cv2.Circle(frame, new Point(1280, 640), 10, new Scalar(0, 150, 255), -1);

        var detection = new CnNameplateDetector().Detect(frame, isMaxZoom: false);
        Assert.Equal(NameplateState.InView, detection.State);
        Assert.InRange(detection.LabelCenter.X, 0.56, 0.57);
        Assert.InRange(detection.LabelCenter.Y, 0.29, 0.30);
    }

    [ReplayFact(nameof(Phase01Dir), nameof(Phase02Dir))]
    public void CnNameplateDetector_ComputesAnchorWith47Over1080Offset_AndPreventsSelfTraining()
    {
        using var originMax = LoadImage(Phase01Dir, "origin_max.png");
        using var repeatMax = LoadImage(Phase01Dir, "repeat_max.png");
        using var a00Max = LoadImage(Phase02Dir, "a00_max.png");

        // Extract known nameplate template from origin_max.png (Phase 0.1 ROI 0.486,0.384,0.549,0.404).
        using var plateTpl = RescueDialogReader.CropGrayTemplate(originMax, new UvRect(0.486, 0.384, 0.549, 0.404));
        var detector = new CnNameplateDetector();

        var detOrigin = detector.Detect(originMax, isMaxZoom: true, knownPlateTemplate: plateTpl);
        Assert.Equal(NameplateState.InView, detOrigin.State);
        Assert.True(detOrigin.IsTemplateRecovery);
        Assert.InRange(detOrigin.Anchor.X, 0.510, 0.525);
        Assert.InRange(detOrigin.Anchor.Y, 0.432, 0.443); // Phase 0.1 fixes.json: (0.5174, 0.4376)
        Assert.InRange(detOrigin.Anchor.Y - detOrigin.LabelCenter.Y, CnNameplateDetector.AnchorOffsetYPerHeight - 1e-6, CnNameplateDetector.AnchorOffsetYPerHeight + 1e-6);

        // Template-recovered detection MUST NOT be re-learned (prevents self-training drift).
        Assert.Null(CnNameplateDetector.ExtractTemplateForCaching(originMax, detOrigin));

        var detRepeat = detector.Detect(repeatMax, isMaxZoom: true, knownPlateTemplate: plateTpl);
        Assert.Equal(NameplateState.InView, detRepeat.State);
        Assert.InRange(detRepeat.Anchor.X, 0.468, 0.480);
        Assert.InRange(detRepeat.Anchor.Y, 0.573, 0.584); // Phase 0.1 fixes.json: (0.4732, 0.5786)

        // Phase 0.2 plaza fixture projection on a00_max.png rounds to the recorded entrance.
        var detA00 = detector.Detect(a00Max, isMaxZoom: true, knownPlateTemplate: plateTpl);
        Assert.Equal(NameplateState.InView, detA00.State);
        var projected = Phase02PlazaFixture.Project(detA00.Anchor);
        AssertRecordedFix(projected);
    }

    [ReplayFact(nameof(Phase01Dir), nameof(AtlasPath))]
    public void AtlasRegistration_SingleCalibratedScale_MatchesRealAtlas_FitsGridDiff_AndRejectsWeakTexture()
    {
        Assert.True(File.Exists(AtlasPath), $"Missing stitched atlas: {AtlasPath}");
        using var atlas = Cv2.ImRead(AtlasPath, ImreadModes.Color);
        using var originMax = LoadImage(Phase01Dir, "origin_max.png");
        using var originGrid = LoadImage(Phase01Dir, "origin_grid.png");
        using var preMax = LoadImage(Phase01Dir, "pre_max.png");
        using var plateTpl = RescueDialogReader.CropGrayTemplate(originMax, new UvRect(0.486, 0.384, 0.549, 0.404));

        var grid = new StubIslandGrid();
        var proj = CalibratedCn2KProjection(grid.Metadata.Key);
        var reg = new AtlasRegistration();
        var detector = new CnNameplateDetector();

        var detOrigin = detector.Detect(originMax, isMaxZoom: true, knownPlateTemplate: plateTpl);
        var resOrigin = reg.Register(originMax, atlas, grid.Metadata.Atlas!, proj, detOrigin.Anchor, detOrigin.LabelBox);
        Assert.True(resOrigin.Score >= 0.70, $"score={resOrigin.Score}");
        AssertRecordedFix(resOrigin.Point);

        // 16-cell chunk green-line diff calibration on real (origin_max, origin_grid) pair.
        bool fitOk = AtlasRegistration.TryFitGridDiff(originMax, originGrid, uv =>
            reg.Register(originMax, atlas, grid.Metadata.Atlas!, proj, uv, detOrigin.LabelBox, null, resOrigin.Point).Point,
            out var fit);
        Assert.True(fitOk);
        Assert.NotNull(fit);
        var refined = fit!.Project(detOrigin.Anchor);
        AssertRecordedFix(refined);

        var detPre = detector.Detect(preMax, isMaxZoom: true, knownPlateTemplate: plateTpl);
        var resPre = reg.Register(preMax, atlas, grid.Metadata.Atlas!, proj, detPre.Anchor, detPre.LabelBox);
        Assert.True(resPre.Score >= 0.65, $"score={resPre.Score}");
        AssertRecordedFix(resPre.Point, "pre");

        // Weak / uniform repetitive sand frame MUST be rejected with WeakTexture.
        using var flatSand = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(165, 200, 215));
        var ex = Assert.Throws<LocalizationException>(() =>
            reg.Register(flatSand, atlas, grid.Metadata.Atlas!, proj, new Uv(0.5, 0.45)));
        Assert.Equal(LocalizationFailure.WeakTexture, ex.Failure);
        Assert.Contains("textureEnergy=0", ex.Message);
        Assert.Contains("validPixels=", ex.Message);
        Assert.Contains("usedGridFit=False", ex.Message);

        // Equally strong periodic peaks must fail even when the gradient is strong.
        for (int x = 0; x < flatSand.Width; x += 64)
            Cv2.Rectangle(flatSand, new Rect(x, 0, 32, flatSand.Height), Scalar.Black, -1);
        Assert.True(AtlasRegistration.HasSufficientTexture(flatSand));
        var repeated = Assert.Throws<LocalizationException>(() =>
            reg.Register(flatSand, flatSand, grid.Metadata.Atlas!, proj, new Uv(0.5, 0.45)));
        Assert.Equal(LocalizationFailure.WeakTexture, repeated.Failure);
        Assert.Contains("score=", repeated.Message);
        Assert.Contains("secondPeak=", repeated.Message);
        Assert.Contains("margin=", repeated.Message);
        Assert.DoesNotContain("NaN", repeated.Message);
    }

    [ReplayFact(nameof(Phase01Dir), nameof(AtlasPath))]
    public async Task WeakTexture_ReacquiresOnceAndCalibratesWithoutReopeningMap()
    {
        string min = Path.Combine(Phase01Dir, "origin_min.png");
        string center = Path.Combine(Phase01Dir, "origin_center.png");
        string max = Path.Combine(Phase01Dir, "origin_max.png");
        var frames = new PathFrameSource(min, min, min, center, max, max, max, max, Path.Combine(Phase01Dir, "origin_grid.png"));
        var input = new RecordingMapInput();
        using var localizer = new TwoStageMapLocalizer(input, frames, new MapZoomReader(),
            new CnNameplateDetector(), new AtlasRegistration(), _ => Cv2.ImRead(AtlasPath),
            (key, _) => CalibratedCn2KProjection(key) with { AtlasPixelsPerScreenWidth = 1200 },
            options: new TwoStageMapLocalizerOptions { MinSafeBox = new UvRect(0.35, 0.25, 0.65, 0.65) },
            delayAsync: (_, _) => Task.CompletedTask);

        var fix = await localizer.LocateAsync(new StubIslandGrid(), FixReason.Start, null, CancellationToken.None);
        Assert.Equal("origin_max.png#7", fix.EvidenceId);
        AssertRecordedFix(fix.Point);
        Assert.Equal(1, localizer.MapOpenCount);
        Assert.Equal(2, input.Holds.Count(h => h.Keys == KeyMask.M));
        Assert.Single(input.Holds.Where(h => h.Keys != KeyMask.M && h.Mode == InputMode.Map));
        Assert.Equal(2, input.Clicks.Count);
        Assert.All(input.Clicks, click => Assert.Equal(MapZoomReader.LoadGridTogglePoint, click));
    }

    [ReplayFact(nameof(Phase01Dir), nameof(AtlasPath))]
    public async Task TwoStageMapLocalizer_EnforcesStrictMinCenterMaxOrder_AndUsesMapMode()
    {
        Assert.True(File.Exists(AtlasPath), $"Missing stitched atlas: {AtlasPath}");
        string pInitial = Path.Combine(Phase01Dir, "initial.png");
        string pMin = Path.Combine(Phase01Dir, "origin_min.png");
        string pCenter = Path.Combine(Phase01Dir, "origin_center.png");
        string pMax = Path.Combine(Phase01Dir, "origin_max.png");

        using var initialMat = Cv2.ImRead(pInitial, ImreadModes.Color);
        using var hudTpl = RescueDialogReader.CropGrayTemplate(initialMat, RescueDialogReader.HudRoi);
        var rescueReader = new RescueDialogReader(new RescueDialogTemplates { HudTemplate = hudTpl });

        var input = new RecordingMapInput();
        var frames = new PathFrameSource(
            pMin, pMin, pMin, pMin, pMin, pMin, // delayed HUD
            pInitial, pInitial,   // 2x HUD before opening M
            pInitial, pInitial,   // map fade
            pMin,                 // Map open check
            pMin, pInitial, pMin, pMin, // lost slider resets consecutive confirmations
            pCenter,              // Centered at Min zoom
            pInitial, pMax, pMax, // delayed slider at MAX
            pMax,                 // Fine-centered at Max zoom
            pInitial, pInitial);  // 2x HUD after closing M

        var grid = new StubIslandGrid();
        using var localizer = new TwoStageMapLocalizer(
            input,
            frames,
            new MapZoomReader(),
            new CnNameplateDetector(),
            new AtlasRegistration(),
            _ => Cv2.ImRead(AtlasPath, ImreadModes.Color),
            (key, _) => CalibratedCn2KProjection(key),
            hudCheck: f => rescueReader.IsHudVisible(f, out _),
            options: new TwoStageMapLocalizerOptions
            {
                KeyTap = TimeSpan.Zero,
                PanSettle = TimeSpan.Zero,
                PollInterval = TimeSpan.Zero,
                ScrollSpacing = TimeSpan.Zero,
                MinSafeBox = new UvRect(0.35, 0.25, 0.65, 0.65)
            },
            delayAsync: (_, _) => Task.CompletedTask);

        var fix = await localizer.LocateAsync(grid, FixReason.Start, null, CancellationToken.None);

        Assert.Equal(1, localizer.MapOpenCount);
        AssertRecordedFix(fix.Point);
        Assert.Equal(0, fix.Layer);
        Assert.Equal(InputMode.World, input.Mode);

        // Strict ordering: MinConfirmed -> MinCnFound -> MinCentered -> MaxConfirmed -> MaxFineCentered -> Registered -> Closed.
        var trace = localizer.LastStageTrace;
        int idxMin = trace.ToList().IndexOf(MapLocalizeStage.MinConfirmed);
        int idxCenter = trace.ToList().IndexOf(MapLocalizeStage.MinCentered);
        int idxMax = trace.ToList().IndexOf(MapLocalizeStage.MaxConfirmed);
        int idxReg = trace.ToList().IndexOf(MapLocalizeStage.Registered);
        int idxClosed = trace.ToList().IndexOf(MapLocalizeStage.Closed);
        Assert.True(idxMin > 0 && idxMin < idxCenter && idxCenter < idxMax && idxMax < idxReg && idxReg < idxClosed,
            $"Invalid stage order: {string.Join(" -> ", trace)}");
    }

    private sealed class StubLandmarkMatcher(LandmarkObservation? obs) : ILandmarkMatcher
    {
        public LandmarkObservation? Match(CapturedFrame frame, ImmutableArray<Anchor> landmarks, GridPoint? prior) => obs;
    }

    [ReplayFact(nameof(Phase01Dir))]
    public async Task LandmarkLocalizer_SupportsMapWithoutMapUi_AndRejectsUnavailableLandmarks()
    {
        string pInitial = Path.Combine(Phase01Dir, "initial.png");
        var landmark = new Anchor("plaza-fountain", new GridPoint(50, 50), 0, 0, 0, 0.3);
        var staticGrid = new StubIslandGrid(supportsMapUi: false, landmarks: [landmark]);

        var okLocalizer = new LandmarkLocalizer(
            new PathFrameSource(pInitial),
            new StubLandmarkMatcher(new LandmarkObservation(new GridPoint(50.2, 49.8), 0, 0, 0.35, 0.91, 2, IsUnique: true)));
        var fix = await okLocalizer.LocateAsync(staticGrid, FixReason.Start, null, CancellationToken.None);
        Assert.Equal(50, (int)Math.Round(fix.Point.Col));
        Assert.Equal(50, (int)Math.Round(fix.Point.Row));

        var missingLocalizer = new LandmarkLocalizer(
            new PathFrameSource(pInitial),
            new StubLandmarkMatcher(null));
        var ex = await Assert.ThrowsAsync<LocalizationException>(() =>
            missingLocalizer.LocateAsync(staticGrid, FixReason.Start, null, CancellationToken.None));
        Assert.Equal(LocalizationFailure.LandmarkUnavailable, ex.Failure);
    }

    [ReplayFact(nameof(Phase01Dir), nameof(AtlasPath))]
    public async Task MaxZoomLostAfterClampedMin_PansTowardMinAnchorWithoutFallback()
    {
        Assert.True(File.Exists(AtlasPath), $"Missing stitched atlas: {AtlasPath}");
        string pInitial = Path.Combine(Phase01Dir, "initial.png");
        string pMin = Path.Combine(Phase01Dir, "origin_min.png");
        string pMax = Path.Combine(Phase01Dir, "origin_max.png");

        using var initialMat = Cv2.ImRead(pInitial, ImreadModes.Color);
        using var hudTpl = RescueDialogReader.CropGrayTemplate(initialMat, RescueDialogReader.HudRoi);
        var rescueReader = new RescueDialogReader(new RescueDialogTemplates { HudTemplate = hudTpl });

        var input = new RecordingMapInput();
        var frames = new PathFrameSource(
            pInitial, pInitial, // 2x HUD before opening M
            pMin,               // Map open check
            pMin, pMin,         // 2x MIN zoom
            pMin,               // step 0 min center (outside tight MinSafeBox -> pans)
            pMin,               // step 1 MaxMinPanSteps reached (returns clamped minAnchor)
            pMax, pMax,         // 2x MAX zoom
            pInitial,           // MAX zoom NotFound after clamped min -> pans toward minAnchor
            pMax, pMax,         // Re-acquired in view and fine-centered at MAX zoom
            pInitial, pInitial);// 2x HUD after closing M

        using var localizer = new TwoStageMapLocalizer(
            input,
            frames,
            new MapZoomReader(),
            new CnNameplateDetector(),
            new AtlasRegistration(),
            _ => Cv2.ImRead(AtlasPath, ImreadModes.Color),
            (key, _) => CalibratedCn2KProjection(key),
            hudCheck: f => rescueReader.IsHudVisible(f, out _),
            options: new TwoStageMapLocalizerOptions
            {
                KeyTap = TimeSpan.Zero,
                PanSettle = TimeSpan.Zero,
                PollInterval = TimeSpan.Zero,
                ScrollSpacing = TimeSpan.Zero,
                MaxMinPanSteps = 1,
                MaxFallbackToMin = 0,
                MinSafeBox = new UvRect(0.42, 0.42, 0.58, 0.58)
            },
            delayAsync: (_, _) => Task.CompletedTask);

        var fix = await localizer.LocateAsync(new StubIslandGrid(), FixReason.Start, null, CancellationToken.None);

        AssertRecordedFix(fix.Point);
        Assert.Equal(1, localizer.MapOpenCount);
        Assert.Contains(input.Holds, h => h.Mode == InputMode.Map && h.Keys == KeyMask.W);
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
