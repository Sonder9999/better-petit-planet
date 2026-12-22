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
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class LocalizationHardeningTest(ITestOutputHelper output)
{
    [Fact]
    public void MapPanOdometry_SouthwestPanPrunesNortheastAndPreservesCenterOverlapBuffer()
    {
        var spec = new GridSpec(208, 192, 0.6, 0.6, 0);
        var targetCenter = new Uv(0.50, 0.43);

        // Simulate panning SW (A + S) during min-zoom search and slight fine adjustment at max zoom.
        var odom = new MapPanOdometry(spec);
        odom.RecordPan(KeyMask.A, TimeSpan.FromMilliseconds(120), isMaxZoom: false);
        odom.RecordPan(KeyMask.S, TimeSpan.FromMilliseconds(120), isMaxZoom: false);
        odom.RecordPan(KeyMask.A | KeyMask.S, TimeSpan.FromMilliseconds(60), isMaxZoom: true);

        var bounds = odom.BuildSearchBounds(new Uv(0.47, 0.46), isMaxZoom: true, targetCenter);
        Assert.Equal("SW", bounds.QuadrantLabel);
        Assert.Equal(3, odom.Steps.Count);
        Assert.True(odom.NetHoldXMs < 0 && odom.NetHoldYMs > 0);
        Assert.True(bounds.Contains(40, 150), "SW beach must remain inside SW bounds.");
        Assert.True(bounds.Contains(104, 96), "Center axis overlap buffer must retain midlines.");
        Assert.False(bounds.Contains(168, 42), "Opposite NE beach must be pruned.");

        // Near-center small displacement must stay unconstrained so center-axis players are never pruned.
        var centerOdom = new MapPanOdometry(spec);
        centerOdom.RecordPan(KeyMask.A, TimeSpan.FromMilliseconds(20), isMaxZoom: true);
        var centerBounds = centerOdom.BuildSearchBounds(new Uv(0.49, 0.44), isMaxZoom: true, targetCenter);
        Assert.Equal("Center", centerBounds.QuadrantLabel);
        Assert.False(centerBounds.IsConstrained(spec.Width, spec.Height));
    }

    [Fact]
    public void QuadrantConstraint_PreventsSouthwestBeachFromMatchingStrongerNortheastTwin()
    {
        const int ppc = 16;
        const int mapW = 208, mapH = 192;
        using var atlas = new Mat(mapH * ppc, mapW * ppc, MatType.CV_8UC3, new Scalar(140, 90, 30));

        // Build identical richly textured beach patch; place clean copy in NE (col=168, row=42)
        // and slightly perturbed copy in SW (col=40, row=150) so unconstrained NCC favors NE.
        using var beachPatch = BuildTexturedPatch(30 * ppc, 22 * ppc, seed: 101);
        beachPatch.CopyTo(new Mat(atlas, new Rect(153 * ppc, 31 * ppc, beachPatch.Cols, beachPatch.Rows)));

        using var swPatch = beachPatch.Clone();
        // Local remodel perturbation in SW patch so NE twin has strictly higher global RGB score.
        Cv2.Rectangle(swPatch, new Rect(4 * ppc, 4 * ppc, 7 * ppc, 5 * ppc), new Scalar(215, 225, 230), -1);
        swPatch.CopyTo(new Mat(atlas, new Rect(25 * ppc, 139 * ppc, swPatch.Cols, swPatch.Rows)));

        // Build live frame viewing the beach patch centered at SW (col=40, row=150), matching clean beach appearance.
        const int vw = 1280, vh = 720;
        var roi = AtlasRegistration.RegistrationViewRoi;
        var atlasMeta = new Atlas("mem-quad", "sha", ppc, new GridPoint(0, 0), 0);
        const double viewCellsX = 24.0;
        const double viewCellsY = 16.0;
        var proj = new MaxZoomProjection(
            new MapKey("test", "1"), vw, vh, "quad-test",
            viewCellsX * ppc / (roi.Right - roi.Left),
            viewCellsY * ppc / (roi.Bottom - roi.Top));

        using var frame = RenderViewportFromAtlas(atlas, ppc, vw, vh, roi, centerCol: 168.0, centerRow: 42.0, viewCellsX, viewCellsY);
        var anchor = new Uv((roi.Left + roi.Right) * 0.5, (roi.Top + roi.Bottom) * 0.5);

        // Without quadrant bounds, the clean NE twin wins (demonstrating the original cross-quadrant bug).
        var unconstrained = new AtlasRegistration().Register(frame, atlas, atlasMeta, proj, anchor, minScore: 0.55, minPeakMargin: 0.01);
        Assert.InRange(unconstrained.Point.Col, 165.0, 171.0);
        Assert.InRange(unconstrained.Point.Row, 39.0, 45.0);

        // With SW pan-odometry bounds, NE is masked out and registration locks cleanly onto SW (40, 150).
        var odom = new MapPanOdometry(new GridSpec(mapW, mapH, 0.6, 0.6, 0));
        odom.RecordPan(KeyMask.A, TimeSpan.FromMilliseconds(140), isMaxZoom: false);
        odom.RecordPan(KeyMask.S, TimeSpan.FromMilliseconds(140), isMaxZoom: false);
        var swBounds = odom.BuildSearchBounds(anchor, isMaxZoom: true, new Uv(0.50, 0.43));
        Assert.Equal("SW", swBounds.QuadrantLabel);

        var constrained = new AtlasRegistration().Register(
            frame, atlas, atlasMeta, proj, anchor, searchBounds: swBounds);
        output.WriteLine($"[QUADRANT] unconstrained=({unconstrained.Point.Col:F1},{unconstrained.Point.Row:F1}) -> SW constrained=({constrained.Point.Col:F1},{constrained.Point.Row:F1}) score={constrained.Score:F3} margin={constrained.SecondPeakMargin:F3}");
        Assert.InRange(constrained.Point.Col, 38.0, 42.0);
        Assert.InRange(constrained.Point.Row, 148.0, 152.0);
    }

    [Fact]
    public void GridDiffResolution_ResolvesAccuratelyUnderLowRgbScore_WithPriorOrQuadrantBounds()
    {
        const int ppc = 16;
        const int mapW = 208, mapH = 192;
        using var atlas = BuildFullTexturedIslandAtlas(mapW, mapH, ppc, seed: 77);

        // True player pose in SW quadrant (col=54.3, row=151.6 -> chunk (3, 9), sub-chunk offset (6.3, 7.6)).
        const double trueCol = 54.3;
        const double trueRow = 151.6;
        const int vw = 1280, vh = 720;
        var roi = AtlasRegistration.RegistrationViewRoi;
        const double viewCellsX = 36.0;
        const double viewCellsY = 24.0;
        var atlasMeta = new Atlas("mem-grid", "sha", ppc, new GridPoint(0, 0), 0);
        var proj = new MaxZoomProjection(
            new MapKey("test", "1"), vw, vh, "grid-low-rgb",
            viewCellsX * ppc / (roi.Right - roi.Left),
            viewCellsY * ppc / (roi.Bottom - roi.Top));
        var anchor = new Uv((roi.Left + roi.Right) * 0.5, (roi.Top + roi.Bottom) * 0.5);

        using var cleanFrame = RenderViewportFromAtlas(atlas, ppc, vw, vh, roi, trueCol, trueRow, viewCellsX, viewCellsY);

        // Apply heavy dusk/night tint + partial renovation occlusion + contrast noise so raw RGB NCC drops into [0.35, 0.50].
        using var lowRgbFrame = DegradeFrameToLowRgbNcc(cleanFrame, atlas, atlasMeta, proj, anchor, out double rawRgbScore);
        output.WriteLine($"[LOW-RGB SYNTHETIC] degraded raw RGB NCC = {rawRgbScore:F3} (strictly below 0.65 WeakTexture threshold)");
        Assert.InRange(rawRgbScore, 0.30, 0.54);

        // Build paired green 16x16 region-load grid frame at exact world chunk lines (col=48,64; row=144,160).
        using var gridFrame = OverlayChunkGridLines(lowRgbFrame, roi, trueCol, trueRow, viewCellsX, viewCellsY);

        var registration = new AtlasRegistration();
        var spec = new GridSpec(mapW, mapH, 0.6, 0.6, 0);
        var swBounds = new MapSearchBounds(0, 128, 72, 192, new GridPoint(50, 150), "SW");

        // 1. With Digital Twin prior drifted by ~5.5 cells, green-line resolution snaps to exact sub-cell truth!
        bool okPrior = registration.TryResolveFromGridDiff(
            lowRgbFrame, gridFrame, atlas, atlasMeta, proj, anchor, nameplateBox: null,
            priorCell: new GridPoint(trueCol + 4.2, trueRow - 3.6),
            maxPriorRadiusCells: 14.0,
            searchBounds: swBounds,
            out var resPrior,
            gridSpec: spec);
        Assert.True(okPrior);
        Assert.NotNull(resPrior);
        double errPrior = NavMath.Distance(resPrior!.Point.Col - trueCol, resPrior.Point.Row - trueRow);
        output.WriteLine($"[LOW-RGB + PRIOR + GREEN GRID] resolved=({resPrior.Point.Col:F2},{resPrior.Point.Row:F2}) truth=({trueCol:F2},{trueRow:F2}) err={errPrior:F2}c score={resPrior.Score:F3} gridFit={resPrior.UsedPerspectiveGrid}");
        Assert.True(resPrior.UsedPerspectiveGrid);
        Assert.True(errPrior <= 0.6, $"Expected <= 0.6 cell error, got {errPrior:F2}");

        // 2. Without prior (Start fix), using only SW quadrant bounds + green lines, resolves accurately!
        bool okQuad = registration.TryResolveFromGridDiff(
            lowRgbFrame, gridFrame, atlas, atlasMeta, proj, anchor, nameplateBox: null,
            priorCell: null,
            maxPriorRadiusCells: null,
            searchBounds: swBounds,
            out var resQuad,
            gridSpec: spec);
        Assert.True(okQuad);
        Assert.NotNull(resQuad);
        double errQuad = NavMath.Distance(resQuad!.Point.Col - trueCol, resQuad.Point.Row - trueRow);
        output.WriteLine($"[LOW-RGB + SW QUADRANT + GREEN GRID] resolved=({resQuad.Point.Col:F2},{resQuad.Point.Row:F2}) truth=({trueCol:F2},{trueRow:F2}) err={errQuad:F2}c score={resQuad.Score:F3}");
        Assert.True(resQuad.UsedPerspectiveGrid);
        Assert.True(errQuad <= 0.6, $"Expected <= 0.6 cell error, got {errQuad:F2}");
    }

    [Fact]
    public async Task TwoStageLocalizer_EndToEnd_LowRgbRecoversViaLoadGridInsteadOfWeakTextureAbort()
    {
        const int ppc = 16;
        const int mapW = 208, mapH = 192;
        using var atlas = BuildFullTexturedIslandAtlas(mapW, mapH, ppc, seed: 88);

        const double trueCol = 54.4;
        const double trueRow = 151.3;
        const int vw = 1280, vh = 720;
        var roi = AtlasRegistration.RegistrationViewRoi;
        const double viewCellsX = 36.0;
        const double viewCellsY = 24.0;
        var mapKey = new MapKey("island-lowrgb", "v1");
        var atlasMeta = new Atlas("mem-e2e", "sha", ppc, new GridPoint(0, 0), 0);
        var proj = new MaxZoomProjection(
            mapKey, vw, vh, "e2e-proj",
            viewCellsX * ppc / (roi.Right - roi.Left),
            viewCellsY * ppc / (roi.Bottom - roi.Top));
        var anchor = new Uv(0.50, 0.43);

        using var cleanMax = RenderViewportFromAtlas(atlas, ppc, vw, vh, roi, trueCol, trueRow, viewCellsX, viewCellsY, anchor);
        using var lowRgbBase = DegradeFrameToLowRgbNcc(cleanMax, atlas, atlasMeta, proj, anchor, out double rawRgb);
        Assert.InRange(rawRgb, 0.30, 0.54);

        using var minOffScreenSw = CreateMapFrameWithZoomAndNameplate(vw, vh, zoomFraction: 0.0, labelPos: new Uv(0.20, 0.60));
        using var minCentered = CreateMapFrameWithZoomAndNameplate(vw, vh, zoomFraction: 0.0, labelPos: new Uv(0.50, 0.386));
        using var maxPlain = AddMapChromeAndNameplate(lowRgbBase, zoomFraction: 1.0, anchorUv: anchor);
        using var maxWithGrid = OverlayChunkGridLines(maxPlain, roi, trueCol, trueRow, viewCellsX, viewCellsY, anchor);

        // Scripted capture stream matching LocateAsync sequence:
        // Open check (1) -> Min confirm (2) -> Min center step 0 (SW off-center, triggers A pan) ->
        // Min center step 1 (still low, triggers S pan) -> Min center step 2 (centered!) ->
        // Max confirm (2) -> Max acquire (InView centered, low RGB triggers WeakTexture -> LoadGrid toggle -> green grid frame!)
        using var minSwStep2 = CreateMapFrameWithZoomAndNameplate(vw, vh, zoomFraction: 0.0, labelPos: new Uv(0.50, 0.62));
        var frames = new ScriptedMapFrames(
            minOffScreenSw, // IsMapOpen
            minOffScreenSw, minOffScreenSw, // SeekMin (2 frames)
            minOffScreenSw, // CenterMin step 0 -> pans A
            minSwStep2,     // CenterMin step 1 -> pans S
            minCentered,    // CenterMin step 2 -> centered!
            maxPlain, maxPlain, // SeekMax (2 frames)
            maxPlain,       // AcquireMax -> InView inside MaxSafeBox -> Register fails RGB -> enters WeakTexture catch -> CalibrateViaLoadGrid
            maxWithGrid);   // LoadGrid toggled frame -> TryResolveFromGridDiff succeeds!

        var input = new RecordingInput(vw, vh);
        var grid = new SimpleIslandGrid(mapKey, mapW, mapH, atlasMeta);
        using var localizer = new TwoStageMapLocalizer(
            input, frames, new MapZoomReader(), new CnNameplateDetector(), new AtlasRegistration(),
            _ => atlas.Clone(), (_, _) => proj, delayAsync: (_, _) => Task.CompletedTask);

        var fix = await localizer.LocateAsync(grid, FixReason.LongDistance, new GridPoint(trueCol + 4.5, trueRow - 3.5), CancellationToken.None);
        double err = NavMath.Distance(fix.Point.Col - trueCol, fix.Point.Row - trueRow);

        output.WriteLine($"[E2E LOW-RGB] fix=({fix.Point.Col:F2},{fix.Point.Row:F2}) truth=({trueCol:F2},{trueRow:F2}) err={err:F2}c rawRgb={rawRgb:F3} quad={localizer.LastSearchBounds?.QuadrantLabel} clicks={input.Clicks.Count}");
        Assert.Equal("SW", localizer.LastSearchBounds?.QuadrantLabel);
        Assert.True(input.Clicks.Count >= 2, "Expected LoadGridTogglePoint to be toggled on and restored off.");
        Assert.True(err <= 0.8, $"Expected <= 0.8 cell error after grid-diff recovery, got {err:F2}");
    }

    [Fact]
    public void OfflineRealAtlas_LowRgbSouthwestPatchWithGreenGrid_ResolvesWithoutWeakTexture()
    {
        string? scanDir = Environment.GetEnvironmentVariable("BPP_OFFLINE_SCAN_DIR");
        if (string.IsNullOrWhiteSpace(scanDir) || !Directory.Exists(scanDir))
            return;

        string squarePath = Path.Combine(scanDir, IslandAtlasBinding.StitchedSquareFileName);
        if (!File.Exists(squarePath))
            return;

        using var atlas = Cv2.ImRead(squarePath, ImreadModes.Color);
        if (atlas.Empty())
            return;

        const int mapW = 208, mapH = 192;
        double ppc = atlas.Width / (double)mapW;
        double origin = 0.5 / ppc - 0.5;
        var atlasMeta = new Atlas("real-square", "sha", ppc, new GridPoint(origin, origin), 0);

        const int vw = 1280, vh = 720;
        var roi = AtlasRegistration.RegistrationViewRoi;
        const double trueCol = 48.5;
        const double trueRow = 152.2;
        const double viewCellsX = 44.0;
        const double viewCellsY = 28.0;
        var anchor = new Uv((roi.Left + roi.Right) * 0.5, (roi.Top + roi.Bottom) * 0.5);
        var proj = new MaxZoomProjection(
            new MapKey("2_10000030", "real"), vw, vh, "real-offline",
            viewCellsX * ppc / (roi.Right - roi.Left),
            viewCellsY * ppc / (roi.Bottom - roi.Top));

        using var cleanFrame = RenderViewportFromAtlas(atlas, ppc, vw, vh, roi, trueCol, trueRow, viewCellsX, viewCellsY, anchor, origin);
        using var degraded = DegradeFrameToLowRgbNcc(cleanFrame, atlas, atlasMeta, proj, anchor, out double rawRgb);
        using var gridFrame = OverlayChunkGridLines(degraded, roi, trueCol, trueRow, viewCellsX, viewCellsY, anchor);

        var swBounds = new MapSearchBounds(0, 128, 72, 192, new GridPoint(45, 150), "SW");
        var reg = new AtlasRegistration();
        bool ok = reg.TryResolveFromGridDiff(
            degraded, gridFrame, atlas, atlasMeta, proj, anchor, null,
            priorCell: new GridPoint(trueCol + 4.0, trueRow - 4.0),
            maxPriorRadiusCells: 14.0,
            searchBounds: swBounds,
            out var result,
            gridSpec: new GridSpec(mapW, mapH, 0.6, 0.6, 0));

        Assert.True(ok);
        Assert.NotNull(result);
        double err = NavMath.Distance(result!.Point.Col - trueCol, result.Point.Row - trueRow);
        output.WriteLine($"[REAL ATLAS LOW-RGB] rawRgb={rawRgb:F3} resolved=({result.Point.Col:F2},{result.Point.Row:F2}) truth=({trueCol:F2},{trueRow:F2}) err={err:F2}c score={result.Score:F3}");
        Assert.True(err <= 1.0, $"Real atlas error too high: {err:F2} cells");
    }

    private static Mat BuildTexturedPatch(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var patch = new Mat(h, w, MatType.CV_8UC3, new Scalar(170, 210, 225));
        for (int i = 0; i < 160; i++)
        {
            int x = rng.Next(0, Math.Max(1, w - 32));
            int y = rng.Next(0, Math.Max(1, h - 32));
            int bw = rng.Next(12, 48);
            int bh = rng.Next(12, 48);
            var col = new Scalar(rng.Next(30, 230), rng.Next(40, 230), rng.Next(30, 230));
            if (i % 2 == 0)
                Cv2.Rectangle(patch, new Rect(x, y, bw, bh), col, -1);
            else
                Cv2.Circle(patch, new Point(x + bw / 2, y + bh / 2), Math.Min(bw, bh) / 2, col, -1);
        }
        return patch;
    }

    private static Mat BuildFullTexturedIslandAtlas(int mapW, int mapH, int ppc, int seed)
    {
        var rng = new Random(seed);
        var atlas = new Mat(mapH * ppc, mapW * ppc, MatType.CV_8UC3, new Scalar(150, 105, 40));
        Cv2.Rectangle(atlas, new Rect(16 * ppc, 16 * ppc, (mapW - 32) * ppc, (mapH - 32) * ppc), new Scalar(85, 165, 95), -1);
        for (int i = 0; i < 1800; i++)
        {
            int cx = rng.Next(14 * ppc, (mapW - 18) * ppc);
            int cy = rng.Next(14 * ppc, (mapH - 18) * ppc);
            int rw = rng.Next(18, 96);
            int rh = rng.Next(18, 96);
            var col = new Scalar(rng.Next(35, 235), rng.Next(45, 235), rng.Next(35, 235));
            if (i % 3 == 0)
                Cv2.Circle(atlas, new Point(cx, cy), Math.Min(rw, rh) / 2, col, -1);
            else
                Cv2.Rectangle(atlas, new Rect(cx, cy, rw, rh), col, -1);
        }
        return atlas;
    }

    private static Mat RenderViewportFromAtlas(
        Mat atlas, double ppc, int vw, int vh, UvRect roi,
        double centerCol, double centerRow, double viewCellsX, double viewCellsY,
        Uv? anchorUv = null, double gridOrigin = 0.0)
    {
        var anchor = anchorUv ?? new Uv((roi.Left + roi.Right) * 0.5, (roi.Top + roi.Bottom) * 0.5);
        double anchorInViewX = (anchor.X - roi.Left) / (roi.Right - roi.Left);
        double anchorInViewY = (anchor.Y - roi.Top) / (roi.Bottom - roi.Top);

        double leftCell = centerCol - anchorInViewX * viewCellsX;
        double topCell = centerRow - anchorInViewY * viewCellsY;

        int srcX = Math.Clamp((int)Math.Round((leftCell - gridOrigin) * ppc), 0, atlas.Width - 2);
        int srcY = Math.Clamp((int)Math.Round((topCell - gridOrigin) * ppc), 0, atlas.Height - 2);
        int srcW = Math.Clamp((int)Math.Round(viewCellsX * ppc), 2, atlas.Width - srcX);
        int srcH = Math.Clamp((int)Math.Round(viewCellsY * ppc), 2, atlas.Height - srcY);

        var frame = new Mat(vh, vw, MatType.CV_8UC3, new Scalar(35, 55, 65));
        var dstRect = new Rect(
            (int)Math.Round(roi.Left * vw),
            (int)Math.Round(roi.Top * vh),
            (int)Math.Round((roi.Right - roi.Left) * vw),
            (int)Math.Round((roi.Bottom - roi.Top) * vh));
        using var crop = new Mat(atlas, new Rect(srcX, srcY, srcW, srcH));
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(dstRect.Width, dstRect.Height));
        resized.CopyTo(new Mat(frame, dstRect));
        return frame;
    }

    private static Mat DegradeFrameToLowRgbNcc(
        Mat cleanFrame, Mat atlas, Atlas atlasMeta, MaxZoomProjection proj, Uv anchor, out double rawRgbScore)
    {
        // Blend nighttime color-temperature shift + partial remodel rectangles so pure BGR NCC lands in ~0.36..0.50.
        var degraded = cleanFrame.Clone();
        using var floatMat = new Mat();
        degraded.ConvertTo(floatMat, MatType.CV_32FC3);
        Cv2.Split(floatMat, out Mat[] ch);
        try
        {
            // Non-uniform dusk/night channel response (blue boosted, red attenuated)
            ch[0] *= 1.35;
            ch[1] *= 0.80;
            ch[2] *= 0.45;
            Cv2.Merge(ch, floatMat);
        }
        finally { foreach (var c in ch) c.Dispose(); }
        floatMat.ConvertTo(degraded, MatType.CV_8UC3);

        // Add localized remodel/occlusion blocks inside RegistrationViewRoi until raw BGR NCC is in [0.35, 0.50].
        var roi = AtlasRegistration.RegistrationViewRoi;
        int rx = (int)(roi.Left * degraded.Width);
        int ry = (int)(roi.Top * degraded.Height);
        int rw = (int)((roi.Right - roi.Left) * degraded.Width);
        int rh = (int)((roi.Bottom - roi.Top) * degraded.Height);
        var rng = new Random(17);

        rawRgbScore = MeasureRawRgbScore(degraded, atlas, atlasMeta, proj);
        for (int step = 0; step < 30 && rawRgbScore > 0.48; step++)
        {
            int bx = rx + rng.Next(0, Math.Max(1, rw - 90));
            int by = ry + rng.Next(0, Math.Max(1, rh - 70));
            var tint = new Scalar(rng.Next(60, 210), rng.Next(60, 210), rng.Next(60, 210));
            Cv2.Rectangle(degraded, new Rect(bx, by, 85, 65), tint, -1);
            rawRgbScore = MeasureRawRgbScore(degraded, atlas, atlasMeta, proj);
        }
        return degraded;
    }

    private static double MeasureRawRgbScore(Mat frame, Mat atlas, Atlas atlasMeta, MaxZoomProjection proj)
    {
        var roi = AtlasRegistration.RegistrationViewRoi;
        var viewRect = new Rect(
            (int)Math.Floor(roi.Left * frame.Width),
            (int)Math.Floor(roi.Top * frame.Height),
            (int)Math.Ceiling((roi.Right - roi.Left) * frame.Width),
            (int)Math.Ceiling((roi.Bottom - roi.Top) * frame.Height));
        using var view = new Mat(frame, viewRect);
        using var workAtlas = new Mat();
        using var tpl = new Mat();
        Cv2.Resize(atlas, workAtlas, new Size((int)Math.Round(atlas.Width * 0.25), (int)Math.Round(atlas.Height * 0.25)), 0, 0, InterpolationFlags.Area);
        int tw = Math.Max(8, (int)Math.Round((viewRect.Width / (double)frame.Width) * proj.AtlasPixelsPerScreenWidth * 0.25));
        int th = Math.Max(8, (int)Math.Round((viewRect.Height / (double)frame.Height) * proj.AtlasPixelsPerScreenHeight * proj.ScaleYRatio * 0.25));
        Cv2.Resize(view, tpl, new Size(tw, th), 0, 0, InterpolationFlags.Area);
        using var scores = new Mat();
        Cv2.MatchTemplate(workAtlas, tpl, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double maxVal);
        return maxVal;
    }

    private static Mat OverlayChunkGridLines(
        Mat baseFrame, UvRect roi, double centerCol, double centerRow, double viewCellsX, double viewCellsY, Uv? anchorUv = null)
    {
        var gridFrame = baseFrame.Clone();
        var anchor = anchorUv ?? new Uv((roi.Left + roi.Right) * 0.5, (roi.Top + roi.Bottom) * 0.5);
        double anchorInViewX = (anchor.X - roi.Left) / (roi.Right - roi.Left);
        double anchorInViewY = (anchor.Y - roi.Top) / (roi.Bottom - roi.Top);
        double leftCell = centerCol - anchorInViewX * viewCellsX;
        double topCell = centerRow - anchorInViewY * viewCellsY;

        double pxPerCellX = ((roi.Right - roi.Left) * baseFrame.Width) / viewCellsX;
        double pxPerCellY = ((roi.Bottom - roi.Top) * baseFrame.Height) / viewCellsY;
        double roiLeftPx = roi.Left * baseFrame.Width;
        double roiTopPx = roi.Top * baseFrame.Height;

        var green = new Scalar(40, 245, 70);
        for (int c = 0; c <= 224; c += 16)
        {
            int x = (int)Math.Round(roiLeftPx + (c - leftCell) * pxPerCellX);
            if (x >= (int)(baseFrame.Width * 0.17) && x <= (int)(baseFrame.Width * 0.84))
                Cv2.Line(gridFrame, new Point(x, (int)(baseFrame.Height * 0.12)), new Point(x, (int)(baseFrame.Height * 0.72)), green, 4);
        }
        for (int r = 0; r <= 208; r += 16)
        {
            int y = (int)Math.Round(roiTopPx + (r - topCell) * pxPerCellY);
            if (y >= (int)(baseFrame.Height * 0.13) && y <= (int)(baseFrame.Height * 0.72))
                Cv2.Line(gridFrame, new Point((int)(baseFrame.Width * 0.17), y), new Point((int)(baseFrame.Width * 0.84), y), green, 4);
        }
        return gridFrame;
    }

    private static Mat CreateMapFrameWithZoomAndNameplate(int w, int h, double zoomFraction, Uv labelPos)
    {
        var frame = new Mat(h, w, MatType.CV_8UC3, new Scalar(35, 95, 45));
        DrawMapChrome(frame, zoomFraction);
        DrawOutlinedNameplate(frame, labelPos);
        return frame;
    }

    private static Mat AddMapChromeAndNameplate(Mat baseFrame, double zoomFraction, Uv anchorUv)
    {
        var frame = baseFrame.Clone();
        DrawMapChrome(frame, zoomFraction);
        var labelCenter = new Uv(anchorUv.X, anchorUv.Y - CnNameplateDetector.AnchorOffsetYPerHeight);
        DrawOutlinedNameplate(frame, labelCenter);
        return frame;
    }

    private static void DrawMapChrome(Mat frame, double zoomFraction)
    {
        int w = frame.Width, h = frame.Height;
        // Yellow zoom slider fill matching MapZoomReader ROI (x: 0.020..0.055, track y: 0.3514..0.5202).
        int sx = (int)Math.Round(w * 0.026);
        int sw = Math.Max(18, (int)Math.Round(w * 0.018));
        int trackTop = (int)Math.Round(h * MapZoomReader.TrackTopNormY);
        int trackBot = (int)Math.Round(h * MapZoomReader.TrackBottomNormY);
        int fillTop = trackBot - (int)Math.Round((trackBot - trackTop) * Math.Clamp(zoomFraction, 0.0, 1.0));
        Cv2.Rectangle(frame, new Rect(sx - 2, trackTop - 6, sw + 4, (trackBot - trackTop) + 14), new Scalar(40, 40, 40), -1);
        Cv2.Rectangle(frame, new Rect(sx, fillTop, sw, (trackBot + 4) - fillTop), new Scalar(30, 215, 245), -1);

        // Cream bottom tab bar matching MapZoomReader.MapBottomBarRoi (0.060, 0.706, 0.346, 0.769).
        Cv2.Rectangle(frame, new Rect((int)(w * 0.07), (int)(h * 0.715), (int)(w * 0.25), (int)(h * 0.045)), new Scalar(218, 226, 232), -1);
    }

    private static void DrawOutlinedNameplate(Mat frame, Uv labelCenter)
    {
        int w = frame.Width, h = frame.Height;
        int glyphW = Math.Max(12, (int)Math.Round(w * 0.011));
        int glyphH = Math.Max(14, (int)Math.Round(h * 0.019));
        int step = (int)Math.Round(glyphW * 1.35);
        int totalW = step * 3 + glyphW;
        int startX = (int)Math.Round(labelCenter.X * w - totalW * 0.5);
        int startY = (int)Math.Round(labelCenter.Y * h - glyphH * 0.5);

        var outline = new Scalar(35, 42, 48);
        var cream = new Scalar(220, 232, 235);
        for (int i = 0; i < 4; i++)
        {
            int x = startX + i * step;
            Cv2.Rectangle(frame, new Rect(x - 3, startY - 3, glyphW + 6, glyphH + 6), outline, -1);
            Cv2.Rectangle(frame, new Rect(x, startY, glyphW, glyphH), cream, 2);
            Cv2.Line(frame, new Point(x, startY + glyphH / 2), new Point(x + glyphW - 1, startY + glyphH / 2), cream, 2);
        }
    }

    private sealed class RecordingInput(int w, int h) : INavInput
    {
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport { get; } = new(0, 0, w, h, 96, 1);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public List<(KeyMask Keys, TimeSpan Duration)> Holds { get; } = [];
        public List<Uv> Clicks { get; } = [];

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
            ValueTask.FromResult<IAsyncDisposable>(new NoopDispose());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) { Holds.Add((keys, duration)); return Task.CompletedTask; }
        public Task ClickAsync(Uv target, CancellationToken ct) { Clicks.Add(target); return Task.CompletedTask; }
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => Task.CompletedTask;
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => Task.FromResult(0);
        public Task ReleaseAsync() => Task.CompletedTask;
        private sealed class NoopDispose : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class ScriptedMapFrames(params Mat[] frames) : ICaptureFrameSource
    {
        private int _index;

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            int idx = Math.Min(_index++, frames.Length - 1);
            var img = frames[idx].Clone();
            var vp = new NormalizedViewport(0, 0, img.Width, img.Height, 96, 1);
            return ValueTask.FromResult<CapturedFrame?>(new CapturedFrame(img, vp, idx, idx, $"script-{idx}"));
        }
    }

    private sealed class SimpleIslandGrid : INavGridProvider
    {
        public MapMetadata Metadata { get; }
        private readonly int _w, _h;

        public SimpleIslandGrid(MapKey key, int w, int h, Atlas atlas)
        {
            _w = w; _h = h;
            Metadata = new MapMetadata(key, new GridSpec(w, h, 0.6, 0.6, 0), atlas,
                new Anchor("entrance", new GridPoint(104, 96), 0, 0, 0, 0.45),
                ImmutableArray<Anchor>.Empty, SupportsMapUi: true, SupportsRescue: true);
        }

        public IEnumerable<NavCell> Cells => [];
        public bool TryGet(CellId id, out NavCell cell)
        {
            cell = new NavCell(id, 0, Region.OpenArea, Surface.Clear, 1.0, 0, null, null, null);
            return id.Col >= 0 && id.Col < _w && id.Row >= 0 && id.Row < _h && id.Layer == 0;
        }
        public ImmutableArray<NavCell> At(int col, int row) =>
            TryGet(new CellId(col, row, 0), out var c) ? [c] : ImmutableArray<NavCell>.Empty;
        public ImmutableArray<NavEdge> EdgesFrom(CellId from) => ImmutableArray<NavEdge>.Empty;
    }
}
