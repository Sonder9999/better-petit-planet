using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

public enum MapLocalizeStage
{
    Quiescent,
    Open,
    MinConfirmed,
    MinCnFound,
    MinCentered,
    MaxConfirmed,
    MaxFineCentered,
    Registered,
    Closed
}

public sealed record TwoStageMapLocalizerOptions
{
    public UvRect MinSafeBox { get; init; } = new(0.40, 0.32, 0.60, 0.55);
    public UvRect MaxSafeBox { get; init; } = new(0.28, 0.22, 0.72, 0.58);
    public Uv TargetCenter { get; init; } = new(0.50, 0.43);
    public int MaxScrollDetents { get; init; } = 18;
    public TimeSpan ScrollSpacing { get; init; } = TimeSpan.FromMilliseconds(63);
    public TimeSpan KeyTap { get; init; } = TimeSpan.FromMilliseconds(55);
    public TimeSpan PanSettle { get; init; } = TimeSpan.FromMilliseconds(125);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(80);
    public TimeSpan TransitionTimeout { get; init; } = TimeSpan.FromSeconds(6);
    public int MaxUnreadableZoomFrames { get; init; } = 24;
    public TimeSpan LoadGridWait { get; init; } = TimeSpan.FromMilliseconds(420);
    public int MaxMinPanSteps { get; init; } = 12;
    public int MaxFinePanSteps { get; init; } = 6;
    public int MaxFallbackToMin { get; init; } = 1;
    public string? ExpectedPlayerName { get; init; }
    public bool ToggleLoadGridForCalibration { get; init; }
}

public readonly record struct MapPanStep(KeyMask Keys, int HoldMs, bool IsMaxZoom);

/// <summary>
/// Tracks cumulative M-map camera panning from the default map-center view across min-zoom and max-zoom
/// centering stages, producing a coarse player displacement vector and quadrant search bounds with
/// center-axis overlap buffers so symmetric opposite quadrants are pruned cleanly.
/// </summary>
public sealed class MapPanOdometry
{
    private const double MinZoomCellsPerMsX = 0.48;
    private const double MinZoomCellsPerMsY = 0.40;
    private const double MaxZoomCellsPerMsX = 0.28;
    private const double MaxZoomCellsPerMsY = 0.26;
    private const double MinZoomViewportCellsX = 148.0;
    private const double MinZoomViewportCellsY = 92.0;
    private const double MaxZoomViewportCellsX = 79.0;
    private const double MaxZoomViewportCellsY = 49.5;

    private readonly GridSpec _spec;
    private readonly List<MapPanStep> _steps = [];
    private double _camCol;
    private double _camRow;

    public MapPanOdometry(GridSpec spec)
    {
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _camCol = spec.Width * 0.5;
        _camRow = spec.Height * 0.5;
    }

    public IReadOnlyList<MapPanStep> Steps => _steps;
    public int NetHoldXMs { get; private set; }
    public int NetHoldYMs { get; private set; }
    public GridPoint EstimatedCameraCenter => new(_camCol, _camRow);

    public void RecordPan(KeyMask keys, TimeSpan hold, bool isMaxZoom)
    {
        int ms = (int)Math.Round(hold.TotalMilliseconds);
        if (ms <= 0 || keys == KeyMask.None) return;

        int sx = 0, sy = 0;
        if (keys.HasFlag(KeyMask.D)) sx += 1;
        if (keys.HasFlag(KeyMask.A)) sx -= 1;
        if (keys.HasFlag(KeyMask.S)) sy += 1;
        if (keys.HasFlag(KeyMask.W)) sy -= 1;
        if (sx == 0 && sy == 0) return;

        _steps.Add(new MapPanStep(keys, ms, isMaxZoom));
        NetHoldXMs += sx * ms;
        NetHoldYMs += sy * ms;

        double diagScale = (sx != 0 && sy != 0) ? 0.78 : 1.0;
        double rateX = isMaxZoom ? MaxZoomCellsPerMsX : MinZoomCellsPerMsX;
        double rateY = isMaxZoom ? MaxZoomCellsPerMsY : MinZoomCellsPerMsY;

        double marginX = Math.Min(_spec.Width * 0.12, 18.0);
        double marginY = Math.Min(_spec.Height * 0.12, 18.0);
        _camCol = Math.Clamp(_camCol + sx * ms * rateX * diagScale, marginX, Math.Max(marginX, _spec.Width - marginX));
        _camRow = Math.Clamp(_camRow + sy * ms * rateY * diagScale, marginY, Math.Max(marginY, _spec.Height - marginY));
    }

    public GridPoint EstimatePlayerCell(Uv anchorUv, bool isMaxZoom, Uv targetCenter)
    {
        double viewW = isMaxZoom ? MaxZoomViewportCellsX : MinZoomViewportCellsX;
        double viewH = isMaxZoom ? MaxZoomViewportCellsY : MinZoomViewportCellsY;
        double col = Math.Clamp(_camCol + (anchorUv.X - targetCenter.X) * viewW, 0.0, Math.Max(0.0, _spec.Width - 1.0));
        double row = Math.Clamp(_camRow + (anchorUv.Y - targetCenter.Y) * viewH, 0.0, Math.Max(0.0, _spec.Height - 1.0));
        return new GridPoint(col, row);
    }

    public MapSearchBounds BuildSearchBounds(Uv anchorUv, bool isMaxZoom, Uv targetCenter)
    {
        double centerCol = _spec.Width * 0.5;
        double centerRow = _spec.Height * 0.5;
        var est = EstimatePlayerCell(anchorUv, isMaxZoom, targetCenter);
        double dx = est.Col - centerCol;
        double dy = est.Row - centerRow;

        // Require meaningful displacement before pruning an axis, and preserve an overlap buffer band
        // around each centerline so players standing near the map midlines are never falsely pruned.
        double commitX = Math.Clamp(_spec.Width * 0.07, 8.0, 15.0);
        double commitY = Math.Clamp(_spec.Height * 0.07, 8.0, 15.0);
        double bufferX = Math.Clamp(_spec.Width * 0.12, 10.0, 24.0);
        double bufferY = Math.Clamp(_spec.Height * 0.12, 10.0, 24.0);

        double minCol = 0.0, maxCol = _spec.Width;
        double minRow = 0.0, maxRow = _spec.Height;
        string hTag = string.Empty, vTag = string.Empty;

        if (dx <= -commitX)
        {
            maxCol = Math.Min(_spec.Width, centerCol + bufferX);
            hTag = "W";
        }
        else if (dx >= commitX)
        {
            minCol = Math.Max(0.0, centerCol - bufferX);
            hTag = "E";
        }

        if (dy <= -commitY)
        {
            maxRow = Math.Min(_spec.Height, centerRow + bufferY);
            vTag = "N";
        }
        else if (dy >= commitY)
        {
            minRow = Math.Max(0.0, centerRow - bufferY);
            vTag = "S";
        }

        string label = (vTag + hTag) is { Length: > 0 } q ? q : "Center";
        return new MapSearchBounds(minCol, maxCol, minRow, maxRow, est, label);
    }
}

public sealed class TwoStageMapLocalizer : IPositionFixProvider, IDisposable
{
    private readonly INavInput _input;
    private readonly ICaptureFrameSource _frames;
    private readonly MapZoomReader _zoomReader;
    private readonly CnNameplateDetector _nameplateDetector;
    private readonly AtlasRegistration _registration;
    private readonly Func<Atlas, Mat?> _atlasLoader;
    private readonly Func<MapKey, NormalizedViewport, MaxZoomProjection?> _projectionResolver;
    private readonly Func<Mat, bool>? _hudCheck;
    private readonly TwoStageMapLocalizerOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly List<MapLocalizeStage> _lastStages = [];
    private readonly Dictionary<(MapKey Map, int W, int H), MaxZoomProjection> _calibratedProjections = new();
    private Mat? _cachedPlateTemplate;
    private (MapKey Map, int W, int H, bool IsMax)? _cachedPlateScope;

    public int MapOpenCount { get; private set; }
    public IReadOnlyList<MapLocalizeStage> LastStageTrace => _lastStages;
    public MapPanOdometry? LastPanOdometry { get; private set; }
    public MapSearchBounds? LastSearchBounds { get; private set; }

    public TwoStageMapLocalizer(
        INavInput input,
        ICaptureFrameSource frames,
        MapZoomReader zoomReader,
        CnNameplateDetector nameplateDetector,
        AtlasRegistration registration,
        Func<Atlas, Mat?> atlasLoader,
        Func<MapKey, NormalizedViewport, MaxZoomProjection?> projectionResolver,
        Func<Mat, bool>? hudCheck = null,
        TwoStageMapLocalizerOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _zoomReader = zoomReader ?? throw new ArgumentNullException(nameof(zoomReader));
        _nameplateDetector = nameplateDetector ?? throw new ArgumentNullException(nameof(nameplateDetector));
        _registration = registration ?? throw new ArgumentNullException(nameof(registration));
        _atlasLoader = atlasLoader ?? throw new ArgumentNullException(nameof(atlasLoader));
        _projectionResolver = projectionResolver ?? throw new ArgumentNullException(nameof(projectionResolver));
        _hudCheck = hudCheck;
        _options = options ?? new TwoStageMapLocalizerOptions();
        _delayAsync = delayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
    }

    public void ClearCachedTemplate()
    {
        _cachedPlateTemplate?.Dispose();
        _cachedPlateTemplate = null;
        _cachedPlateScope = null;
    }

    public void Dispose() => ClearCachedTemplate();

    private LocalizationException Failure(LocalizationFailure failure, string message) =>
        new(failure, $"{message} stages={string.Join(">", _lastStages)}");

    private LocalizationException NameplateFailure(CapturedFrame frame, bool isMaxZoom, CnNameplateDetection detection, string message)
    {
        Serilog.Log.Warning("Localization:NameplateNotFound maxZoom={IsMaxZoom} frame={Width}x{Height} candidates={CandidateCount}",
            isMaxZoom, frame.Image.Width, frame.Image.Height, detection.CandidateCount);
        return Failure(LocalizationFailure.NameplateNotFound, message);
    }

    internal static bool CanDefer(FixReason reason, LocalizationException error) =>
        reason == FixReason.LongDistance &&
        error.Failure is LocalizationFailure.NameplateNotFound
            or LocalizationFailure.WeakTexture
            or LocalizationFailure.ZoomUnconfirmed
            or LocalizationFailure.CenteringBudgetExceeded;

    public async Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct)
    {
        _lastStages.Clear();
        _lastStages.Add(MapLocalizeStage.Quiescent);

        if (!grid.Metadata.SupportsMapUi || grid.Metadata.Atlas is not { } atlasMeta)
            throw Failure(LocalizationFailure.MapUiUnsupported, "Map does not support M-map localization.");

        using var atlasBgr = _atlasLoader(atlasMeta);
        if (atlasBgr is null || atlasBgr.Empty())
            throw Failure(LocalizationFailure.ProjectionMissing, "Atlas image could not be loaded.");

        var previousMode = _input.Mode;
        bool openedByUs = false;
        bool gridToggleActive = false;
        Exception? failure = null;

        try
        {
            if (_hudCheck is not null && !await WaitForFramesAsync(_hudCheck, 2, ct).ConfigureAwait(false))
            {
                // Self-heal if a previous map screen stayed open: dismiss with Esc and re-confirm 3D HUD.
                bool mapLingering = false;
                using (var checkFrame = await _frames.CaptureAsync(ct).ConfigureAwait(false))
                {
                    if (checkFrame is not null && !checkFrame.Image.Empty())
                        mapLingering = _zoomReader.IsMapOpen(checkFrame.Image);
                }
                if (mapLingering)
                {
                    Serilog.Log.Warning("Localization: lingering map detected before open; sending Esc to restore 3D HUD.");
                    await _input.HoldAsync(KeyMask.Esc, _options.KeyTap, ct).ConfigureAwait(false);
                    await _delayAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                    if (!await WaitForFramesAsync(_hudCheck, 2, ct).ConfigureAwait(false))
                        throw Failure(LocalizationFailure.MapOpenFailed, "3D HUD not confirmed before opening M map.");
                }
                else
                {
                    // Transient UI/fade transition: wait briefly and re-check HUD once before failing.
                    await _delayAsync(TimeSpan.FromMilliseconds(450), ct).ConfigureAwait(false);
                    if (!await WaitForFramesAsync(_hudCheck, 2, ct).ConfigureAwait(false))
                        throw Failure(LocalizationFailure.MapOpenFailed, "3D HUD not confirmed before opening M map.");
                }
            }

            _input.Mode = InputMode.Map;
            await _input.HoldAsync(KeyMask.M, _options.KeyTap, ct).ConfigureAwait(false);
            MapOpenCount++;

            if (!await WaitForFramesAsync(_zoomReader.IsMapOpen, 1, ct).ConfigureAwait(false))
            {
                Serilog.Log.Warning("Localization: M map did not open on first press; retrying M once.");
                await _delayAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
                await _input.HoldAsync(KeyMask.M, _options.KeyTap, ct).ConfigureAwait(false);
                if (!await WaitForFramesAsync(_zoomReader.IsMapOpen, 1, ct).ConfigureAwait(false))
                    throw Failure(LocalizationFailure.MapOpenFailed, "M map did not open.");
            }
            openedByUs = true;
            _lastStages.Add(MapLocalizeStage.Open);
            var odometry = new MapPanOdometry(grid.Metadata.Spec);
            LastPanOdometry = odometry;
            LastSearchBounds = null;

            int fallbacksUsed = 0;
            while (true)
            {
                // Stage 1: Confirm MIN zoom (<= 0.05 on two consecutive frames).
                await SeekZoomEndpointAsync(toMax: false, ct).ConfigureAwait(false);
                _lastStages.Add(MapLocalizeStage.MinConfirmed);

                // Stage 2: Find player nameplate at MIN zoom and center inside MinSafeBox before zooming in.
                Uv? minAnchor = await CenterNameplateAtMinAsync(grid.Metadata, prior, odometry, ct).ConfigureAwait(false);

                // Stage 3: Confirm MAX zoom (>= 0.95 on two consecutive frames).
                await SeekZoomEndpointAsync(toMax: true, ct).ConfigureAwait(false);
                _lastStages.Add(MapLocalizeStage.MaxConfirmed);

                // Stage 4: Re-acquire player nameplate at MAX zoom and fine-center (no blind sweep!).
                var maxHit = await AcquireAndFineCenterAtMaxAsync(grid.Metadata.Key, minAnchor, fallbacksUsed < _options.MaxFallbackToMin, ct, odometry).ConfigureAwait(false);
                if (maxHit is null)
                {
                    fallbacksUsed++;
                    continue;
                }

                using var initialFrame = maxHit.Value.Frame;
                var maxFrame = initialFrame;
                var detection = maxHit.Value.Detection;
                _lastStages.Add(MapLocalizeStage.MaxFineCentered);

                MapSearchBounds GetCurrentSearchBounds()
                {
                    var bounds = odometry.BuildSearchBounds(detection.Anchor, isMaxZoom: true, _options.TargetCenter);
                    LastSearchBounds = bounds;
                    return bounds;
                }

                var searchBounds = GetCurrentSearchBounds();
                Serilog.Log.Information(
                    "Localization:PanOdometry steps={Steps} netMs=({DxMs},{DyMs}) est=({EstC:F1},{EstR:F1}) quadrant={Quad} bounds=[{MinC:F0}..{MaxC:F0},{MinR:F0}..{MaxR:F0}]",
                    odometry.Steps.Count, odometry.NetHoldXMs, odometry.NetHoldYMs,
                    searchBounds.CoarseCenter?.Col ?? double.NaN, searchBounds.CoarseCenter?.Row ?? double.NaN,
                    searchBounds.QuadrantLabel, searchBounds.MinCol, searchBounds.MaxCol, searchBounds.MinRow, searchBounds.MaxRow);

                var projCacheKey = (grid.Metadata.Key, maxFrame.Viewport.Width, maxFrame.Viewport.Height);
                MaxZoomProjection? projection = _calibratedProjections.TryGetValue(projCacheKey, out var cachedProj)
                    ? cachedProj
                    : _projectionResolver(grid.Metadata.Key, maxFrame.Viewport);

                GridPoint? atlasPrior = prior;
                if (prior is { } pr)
                {
                    int pc = Math.Clamp((int)Math.Round(pr.Col), 0, grid.Metadata.Spec.Width - 1);
                    int prow = Math.Clamp((int)Math.Round(pr.Row), 0, grid.Metadata.Spec.Height - 1);
                    var pcells = grid.At(pc, prow);
                    if (pcells.Length == 1)
                    {
                        int pLayer = Math.Max(pcells[0].Id.Layer, pcells[0].BankLayer ?? pcells[0].Id.Layer);
                        if (pLayer > 0)
                            atlasPrior = new GridPoint(pr.Col, pr.Row - pLayer * ElevationParallaxCellsPerLayer);
                    }
                }

                double? maxPriorRadiusCells = atlasPrior.HasValue
                    ? reason switch
                    {
                        FixReason.LongDistance or FixReason.KeyTarget => 14.0,
                        FixReason.Recovery => 24.0,
                        _ => null
                    }
                    : null;

                bool IsPlausiblePlayerCell(int col, int row)
                {
                    var cellsAt = grid.At(col, row);
                    for (int i = 0; i < cellsAt.Length; i++)
                    {
                        var c = cellsAt[i];
                        if (!c.Tags.HasFlag(Region.Ocean) || c.Surface != Surface.Blocked)
                            return true;
                    }
                    return false;
                }

                async Task<(RegistrationResult Reg, bool AllowLargeJump)> CalibrateViaLoadGridAsync()
                {
                    var activeBounds = GetCurrentSearchBounds();
                    await _input.ClickAsync(MapZoomReader.LoadGridTogglePoint, ct).ConfigureAwait(false);
                    gridToggleActive = true;
                    await _delayAsync(_options.LoadGridWait, ct).ConfigureAwait(false);
                    using var gridFrame = await CaptureRequiredAsync(ct).ConfigureAwait(false);
                    // Restore the plain map before registration can throw and trigger a pan.
                    await _input.ClickAsync(MapZoomReader.LoadGridTogglePoint, ct).ConfigureAwait(false);
                    gridToggleActive = false;

                    using (var dbgDiff = new Mat())
                    {
                        Cv2.Absdiff(maxFrame.Image, gridFrame.Image, dbgDiff);
                        var m = Cv2.Mean(dbgDiff);
                        Serilog.Log.Information("Localization:LoadGridCaptured plain={PId} grid={GId} meanAbsDiff=({B:F2},{G:F2},{R:F2})",
                            maxFrame.FrameId, gridFrame.FrameId, m.Val0, m.Val1, m.Val2);
                    }

                    AtlasRegistration.TryCalibrateProjectionFromGridDiff(
                        maxFrame.Image, gridFrame.Image, grid.Metadata.Key, atlasMeta, out var calibrated, referenceProjection: projection);
                    var scale = calibrated ?? projection
                        ?? throw Failure(LocalizationFailure.ProjectionMissing, "No calibrated max-zoom projection for viewport.");
                    if (calibrated is not null)
                        _calibratedProjections[projCacheKey] = calibrated;

                    try
                    {
                        var coarse = _registration.Register(
                            maxFrame.Image, atlasBgr, atlasMeta, scale,
                            detection.Anchor, detection.LabelBox, null,
                            atlasPrior, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: activeBounds);

                        bool fitted = AtlasRegistration.TryFitGridDiff(maxFrame.Image, gridFrame.Image, uv =>
                            _registration.Register(
                                maxFrame.Image, atlasBgr, atlasMeta, scale,
                                uv, detection.LabelBox, null,
                                coarse.Point, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: activeBounds).Point,
                            out var gridFit);
                        var finalReg = fitted && gridFit is not null
                            ? _registration.Register(
                                maxFrame.Image, atlasBgr, atlasMeta, scale,
                                detection.Anchor, detection.LabelBox, gridFit,
                                atlasPrior, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: activeBounds)
                            : coarse;
                        return (finalReg, false);
                    }
                    catch (LocalizationException ex) when (ex.Failure == LocalizationFailure.WeakTexture)
                    {
                        // Direct 16x16 green-line resolution: lock exact sub-chunk offset (col % 16, row % 16)
                        // and snap to the matching chunk using prior or pan-odometry quadrant bounds without
                        // requiring pure RGB template score >= 0.65.
                        if (_registration.TryResolveFromGridDiff(
                                maxFrame.Image, gridFrame.Image, atlasBgr, atlasMeta, scale,
                                detection.Anchor, detection.LabelBox, atlasPrior, maxPriorRadiusCells, activeBounds,
                                out var gridResolved, grid.Metadata.Spec, IsPlausiblePlayerCell) &&
                            gridResolved is not null)
                        {
                            Serilog.Log.Information(
                                "Localization:GridDiffResolved ({Col:F2},{Row:F2}) score={Score:F3} margin={Margin:F3} quadrant={Quad} hadPrior={HasPrior}",
                                gridResolved.Point.Col, gridResolved.Point.Row, gridResolved.Score, gridResolved.SecondPeakMargin,
                                activeBounds.QuadrantLabel, atlasPrior.HasValue);
                            return (gridResolved, false);
                        }

                        // If bounded prior window missed due to genuine drift > maxPriorRadiusCells, still allow
                        // quadrant-constrained chunk resolution from the extracted green grid lines.
                        if (atlasPrior.HasValue && maxPriorRadiusCells.HasValue &&
                            _registration.TryResolveFromGridDiff(
                                maxFrame.Image, gridFrame.Image, atlasBgr, atlasMeta, scale,
                                detection.Anchor, detection.LabelBox, priorCell: null, maxPriorRadiusCells: null, activeBounds,
                                out var quadrantResolved, grid.Metadata.Spec, IsPlausiblePlayerCell) &&
                            quadrantResolved is not null)
                        {
                            Serilog.Log.Warning(
                                "Localization:GridDiffQuadrantRecovered ({Col:F2},{Row:F2}) score={Score:F3} margin={Margin:F3} quadrant={Quad}",
                                quadrantResolved.Point.Col, quadrantResolved.Point.Row, quadrantResolved.Score,
                                quadrantResolved.SecondPeakMargin, activeBounds.QuadrantLabel);
                            return (quadrantResolved, true);
                        }

                        throw;
                    }
                }

                PositionFix Finish(RegistrationResult reg, bool allowLargeJump = false)
                {
                    _lastStages.Add(MapLocalizeStage.Registered);

                    var (point, layer, elevation) = ResolveWithElevationParallax(grid, reg.Point, reg.UsedPerspectiveGrid, allowLargeJump ? null : prior);
                    if (!allowLargeJump && maxPriorRadiusCells is { } maxJump && prior is { } expected)
                    {
                        double jump = NavMath.Distance(point.Col - expected.Col, point.Row - expected.Row);
                        if (jump > maxJump)
                        {
                            Serilog.Log.Warning("Localization: rejecting implausible {Reason} jump {Jump:F1} cells (max {MaxJump:F0}) from ({PCol:F1},{PRow:F1}) to ({Col:F1},{Row:F1}) score={Score:F3}",
                                reason, jump, maxJump, expected.Col, expected.Row, point.Col, point.Row, reg.Score);
                            throw Failure(LocalizationFailure.WeakTexture, $"Implausible {reason} jump ({jump:F1} cells).");
                        }
                    }
                    return new PositionFix(
                        grid.Metadata.Key,
                        point,
                        layer,
                        elevation,
                        detection.OrangeQuadrantDeg,
                        reg.ErrorCells,
                        reg.Score,
                        maxFrame.CaptureEndMs,
                        maxFrame.FrameId);
                }

                bool TryStrictGlobalRecovery(out PositionFix? recovered)
                {
                    recovered = null;
                    if (!maxPriorRadiusCells.HasValue) return false;
                    var activeProj = _calibratedProjections.TryGetValue(projCacheKey, out var cal) ? cal : projection;
                    if (activeProj is null) return false;
                    var activeBounds = GetCurrentSearchBounds();
                    try
                    {
                        // Strict unambiguous threshold, STILL bound by physical pan-odometry quadrant constraints
                        // so recovery can never jump across opposite quadrants (e.g., SW beach -> NE beach).
                        var globalReg = _registration.Register(
                            maxFrame.Image, atlasBgr, atlasMeta, activeProj,
                            detection.Anchor, detection.LabelBox, null,
                            priorCell: null, minScore: 0.72, minPeakMargin: 0.08,
                            maxPriorRadiusCells: null, searchBounds: activeBounds);
                        Serilog.Log.Warning(
                            "Localization: bounded local window (r={Rad:F0}) missed; recovered via strict quadrant-bounded match ({Col:F1},{Row:F1}) score={Score:F3} margin={Margin:F3} quadrant={Quad}",
                            maxPriorRadiusCells.Value, globalReg.Point.Col, globalReg.Point.Row,
                            globalReg.Score, globalReg.SecondPeakMargin, activeBounds.QuadrantLabel);
                        recovered = Finish(globalReg, allowLargeJump: true);
                        return true;
                    }
                    catch (LocalizationException)
                    {
                        return false;
                    }
                }

                try
                {
                    if (projection is not null && !_options.ToggleLoadGridForCalibration)
                    {
                        try
                        {
                            return Finish(_registration.Register(
                                maxFrame.Image, atlasBgr, atlasMeta, projection,
                                detection.Anchor, detection.LabelBox, null,
                                atlasPrior, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: searchBounds));
                        }
                        catch (LocalizationException ex) when (ex.Failure == LocalizationFailure.ProjectionMissing)
                        {
                            // Recover a stale projection using the load grid below.
                        }
                    }
                    var (calReg, allowJump) = await CalibrateViaLoadGridAsync().ConfigureAwait(false);
                    return Finish(calReg, allowJump);
                }
                catch (LocalizationException ex) when (ex.Failure == LocalizationFailure.WeakTexture)
                {
                    Serilog.Log.Warning("Localization:WeakTexture frame={FrameId}, retrying once in map. {Detail}", maxFrame.FrameId, ex.Message);
                    // Only pan when the nameplate sits near the edge; when already centered, panning risks
                    // pushing the nameplate behind HUD while grid-diff calibration can fix projection directly.
                    bool alreadyCentered = detection.Anchor.X is >= 0.35 and <= 0.65 && detection.Anchor.Y is >= 0.25 and <= 0.58;
                    if (!alreadyCentered)
                    {
                        await PanTowardCenterAsync(detection.Anchor, true, ct, maxHoldMs: 35, odometry: odometry).ConfigureAwait(false);
                        using var retry = await CaptureRequiredAsync(ct).ConfigureAwait(false);
                        if (retry.Image.Size() != initialFrame.Image.Size() || _zoomReader.Read(retry.Image).Endpoint != MapZoomEndpoint.Max)
                            throw Failure(LocalizationFailure.ZoomUnconfirmed, "Max zoom lost after registration pan.");
                        maxFrame = retry;
                        detection = _nameplateDetector.Detect(retry.Image, true, GetScopedTemplate(grid.Metadata.Key, retry.Viewport, true), _options.ExpectedPlayerName);
                        if (detection.State != NameplateState.InView)
                            throw NameplateFailure(retry, true, detection, "player nameplate lost after registration pan.");
                        try
                        {
                            var (calReg, allowJump) = await CalibrateViaLoadGridAsync().ConfigureAwait(false);
                            return Finish(calReg, allowJump);
                        }
                        catch (LocalizationException retryError) when (retryError.Failure == LocalizationFailure.WeakTexture)
                        {
                            if (TryStrictGlobalRecovery(out var recovered) && recovered is not null)
                                return recovered;
                            Serilog.Log.Warning("Localization:WeakTexture frame={FrameId} after map retry. {Detail}", retry.FrameId, retryError.Message);
                            throw;
                        }
                    }
                    try
                    {
                        var (calReg, allowJump) = await CalibrateViaLoadGridAsync().ConfigureAwait(false);
                        return Finish(calReg, allowJump);
                    }
                    catch (LocalizationException retryError) when (retryError.Failure == LocalizationFailure.WeakTexture)
                    {
                        if (TryStrictGlobalRecovery(out var recovered) && recovered is not null)
                            return recovered;
                        Serilog.Log.Warning("Localization:WeakTexture frame={FrameId} after map retry. {Detail}", maxFrame.FrameId, retryError.Message);
                        throw;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            try
            {
                if (openedByUs && !ct.IsCancellationRequested)
                {
                    await RestoreMapClosedAsync(gridToggleActive, ct).ConfigureAwait(false);
                    _lastStages.Add(MapLocalizeStage.Closed);
                }
            }
            catch (Exception ex) when (failure is not null)
            {
                // Preserve the original error unless it would allow travel with the map still open.
                if (failure is LocalizationException detection && CanDefer(reason, detection))
                {
                    ct.ThrowIfCancellationRequested();
                    throw Failure(LocalizationFailure.HudNotRestored, $"Map cleanup after {detection.Failure}: {ex.Message}");
                }
                System.Diagnostics.Trace.TraceWarning("Map cleanup after localization failure: {0}", ex);
            }
            finally
            {
                _input.Mode = previousMode;
            }
        }
    }

    private async Task SeekZoomEndpointAsync(bool toMax, CancellationToken ct)
    {
        double? prev = null;
        int detents = 0, unreadable = 0;
        while (true)
        {
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            double? fraction = frame is null || frame.Image.Empty() ? null : _zoomReader.Read(frame.Image).Fraction;
            if (!fraction.HasValue)
            {
                prev = null;
                if (++unreadable >= _options.MaxUnreadableZoomFrames)
                    throw Failure(LocalizationFailure.ZoomUnconfirmed, $"Map zoom slider unreadable after {detents} detents.");
                await _delayAsync(_options.PollInterval, ct).ConfigureAwait(false);
                continue;
            }
            bool confirmed = toMax
                ? MapZoomReader.IsTwoFrameMaxConfirmed(prev, fraction)
                : MapZoomReader.IsTwoFrameMinConfirmed(prev, fraction);
            if (confirmed) return;

            bool alreadyAtEndpoint = toMax
                ? fraction.Value >= MapZoomReader.MaxZoomMinFraction
                : fraction.Value <= MapZoomReader.MinZoomMaxFraction;
            prev = fraction;

            if (!alreadyAtEndpoint)
            {
                if (detents >= _options.MaxScrollDetents) break;
                await _input.ScrollAsync(MapZoomReader.MapCenterScrollPoint, toMax ? 1 : -1, _options.ScrollSpacing, ct).ConfigureAwait(false);
                detents++;
            }
            await _delayAsync(_options.PollInterval, ct).ConfigureAwait(false);
        }
        throw Failure(LocalizationFailure.ZoomUnconfirmed, toMax ? "Max zoom not confirmed on two frames." : "Min zoom not confirmed on two frames.");
    }

    private async Task<Uv?> CenterNameplateAtMinAsync(MapMetadata meta, GridPoint? prior, MapPanOdometry? odometry, CancellationToken ct)
    {
        bool preferSouthDockUnhide = prior is not { } priorPt || priorPt.Row >= meta.Spec.Height * 0.45;
        bool foundOnce = false;
        bool retried = false;
        Uv? prevAnchor = null;
        Uv? prevOffScreen = null;
        int stagnantSteps = 0;
        bool horizontalClamped = false;
        bool verticalClamped = false;
        int offScreenStagnant = 0;
        int unhideSteps = 0;
        int continuePanSteps = 0;
        int offScreenPanMs = 120;
        double dampingX = 1.0;
        double dampingY = 1.0;
        KeyMask lastPanKeys = KeyMask.None;
        KeyMask lastKeyX = KeyMask.None;
        KeyMask lastKeyY = KeyMask.None;
        for (int step = 0; step <= _options.MaxMinPanSteps;)
        {
            using var frame = await CaptureRequiredAsync(ct).ConfigureAwait(false);
            var tpl = GetScopedTemplate(meta.Key, frame.Viewport, isMaxZoom: false);
            var det = _nameplateDetector.Detect(frame.Image, isMaxZoom: false, tpl, _options.ExpectedPlayerName);

            if (det.State == NameplateState.InView)
            {
                if (!foundOnce) { foundOnce = true; _lastStages.Add(MapLocalizeStage.MinCnFound); }
                UpdateTemplateCache(meta.Key, frame.Viewport, isMaxZoom: false, frame.Image, det);
                if (prevAnchor is { } prev &&
                    Math.Abs(det.Anchor.X - prev.X) < 0.015 &&
                    Math.Abs(det.Anchor.Y - prev.Y) < 0.015)
                {
                    stagnantSteps++;
                }
                else
                {
                    stagnantSteps = 0;
                }
                prevAnchor = det.Anchor;
                continuePanSteps = 0;

                // At a map boundary the dominant axis can stop moving while the other
                // axis still needs centering. Zoom magnifies that remaining error.
                if (stagnantSteps >= 2)
                {
                    horizontalClamped |= lastPanKeys is KeyMask.A or KeyMask.D;
                    verticalClamped |= lastPanKeys is KeyMask.W or KeyMask.S;
                    stagnantSteps = 0;
                }
                var target = _options.TargetCenter;
                var pan = new Uv(horizontalClamped ? target.X : det.Anchor.X,
                    verticalClamped ? target.Y : det.Anchor.Y);
                bool relaxedOk = (dampingX < 1.0 || dampingY < 1.0) &&
                    pan.X is >= 0.38 and <= 0.62 && pan.Y is >= 0.30 and <= 0.56;
                if (IsInside(_options.MinSafeBox, pan) || relaxedOk || step == _options.MaxMinPanSteps)
                {
                    _lastStages.Add(MapLocalizeStage.MinCentered);
                    Serilog.Log.Information("Localization:MinCentered anchor=({X:F3},{Y:F3}) step={Step} stagnant={Stagnant}",
                        det.Anchor.X, det.Anchor.Y, step, stagnantSteps);
                    return det.Anchor;
                }
                double ex = pan.X - target.X;
                double ey = pan.Y - target.Y;
                bool moveX = Math.Abs(ex) >= Math.Abs(ey);
                KeyMask nextKey = moveX ? (ex > 0 ? KeyMask.D : KeyMask.A) : (ey > 0 ? KeyMask.S : KeyMask.W);
                if (moveX)
                {
                    if (IsOppositeHorizontal(lastKeyX, nextKey)) dampingX = Math.Max(0.25, dampingX * 0.5);
                    lastKeyX = nextKey;
                }
                else
                {
                    if (IsOppositeVertical(lastKeyY, nextKey)) dampingY = Math.Max(0.25, dampingY * 0.5);
                    lastKeyY = nextKey;
                }
                lastPanKeys = await PanTowardCenterAsync(pan, isMaxZoom: false, ct, damping: moveX ? dampingX : dampingY, odometry: odometry).ConfigureAwait(false);
                step++;
                continue;
            }

            if (det.State == NameplateState.OffScreen && det.OffScreenDirection is { } dir && step < _options.MaxMinPanSteps)
            {
                if (PointerStalled(prevOffScreen, det.LabelCenter))
                {
                    offScreenStagnant++;
                }
                else
                {
                    offScreenStagnant = 0;
                }
                prevOffScreen = det.LabelCenter;

                if (offScreenStagnant >= 2)
                {
                    var hint = new Uv(
                        Math.Clamp(_options.TargetCenter.X + dir.X * 0.40, 0.05, 0.95),
                        Math.Clamp(_options.TargetCenter.Y + dir.Y * 0.35, 0.10, 0.75));
                    Serilog.Log.Information("Localization:MinOffScreenBypassToMax dir=({DX:F2},{DY:F2}) hint=({HX:F2},{HY:F2})",
                        dir.X, dir.Y, hint.X, hint.Y);
                    return hint;
                }

                KeyMask dirKeys = DirectionToKeys(dir.X, dir.Y);
                if (IsOppositeVertical(lastKeyY, dirKeys) || IsOppositeHorizontal(lastKeyX, dirKeys))
                    offScreenPanMs = Math.Max(35, offScreenPanMs / 2);
                if ((dirKeys & (KeyMask.A | KeyMask.D)) != KeyMask.None) lastKeyX = dirKeys & (KeyMask.A | KeyMask.D);
                if ((dirKeys & (KeyMask.W | KeyMask.S)) != KeyMask.None) lastKeyY = dirKeys & (KeyMask.W | KeyMask.S);

                lastPanKeys = await PanByDirectionAsync(dir.X, dir.Y, TimeSpan.FromMilliseconds(offScreenPanMs), isMaxZoom: false, ct, odometry).ConfigureAwait(false);
                step++;
                continue;
            }

            if (!retried)
            {
                retried = true;
                await _delayAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                continue;
            }

            if (lastPanKeys != KeyMask.None && continuePanSteps < 2 && step < _options.MaxMinPanSteps)
            {
                continuePanSteps++;
                step++;
                var hold = TimeSpan.FromMilliseconds(250);
                await _input.HoldAsync(lastPanKeys, hold, ct).ConfigureAwait(false);
                odometry?.RecordPan(lastPanKeys, hold, isMaxZoom: false);
                await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
                continue;
            }

            if (unhideSteps < 2 && step < _options.MaxMinPanSteps)
            {
                var unhideKey = (unhideSteps == 0) == preferSouthDockUnhide ? KeyMask.S : KeyMask.W;
                int unhideMs = unhideSteps == 0 ? 240 : 480;
                unhideSteps++;
                step++;
                lastPanKeys = unhideKey;
                var hold = TimeSpan.FromMilliseconds(unhideMs);
                await _input.HoldAsync(unhideKey, hold, ct).ConfigureAwait(false);
                odometry?.RecordPan(unhideKey, hold, isMaxZoom: false);
                await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
                continue;
            }

            if (_options.MaxMinPanSteps > 0 && prior is { } edgePrior)
            {
                var hint = new Uv(
                    Math.Clamp(edgePrior.Col / Math.Max(1, meta.Spec.Width), 0.08, 0.92),
                    Math.Clamp(edgePrior.Row / Math.Max(1, meta.Spec.Height), 0.12, 0.72));
                Serilog.Log.Information("Localization:MinNotFoundBypassToMax prior=({C:F1},{R:F1}) hint=({HX:F2},{HY:F2})",
                    edgePrior.Col, edgePrior.Row, hint.X, hint.Y);
                return hint;
            }

            throw NameplateFailure(frame, false, det, "player nameplate not found at minimum zoom.");
        }

        throw Failure(LocalizationFailure.CenteringBudgetExceeded, "Could not center player nameplate within minimum-zoom pan budget.");
    }

    private static bool PointerStalled(Uv? previous, Uv current) =>
        previous is { } p && Math.Abs(current.X - p.X) < 0.012 && Math.Abs(current.Y - p.Y) < 0.012;

    internal async Task<(CapturedFrame Frame, CnNameplateDetection Detection)?> AcquireAndFineCenterAtMaxAsync(
        MapKey mapKey, Uv? minAnchor, bool canFallback, CancellationToken ct, MapPanOdometry? odometry = null)
    {
        int recoverySteps = 0;
        Uv? previousPointer = null;
        Uv? previousRecoveryDir = null;
        // 110ms at max zoom moves ~45% of screen height (vs old 300ms which crossed >80% and jumped past the viewport).
        int recoveryPanMs = 110;
        int stalledPans = 0;
        double fineDampingX = 1.0;
        double fineDampingY = 1.0;
        KeyMask lastKeyX = KeyMask.None;
        KeyMask lastKeyY = KeyMask.None;
        bool hadReversal = false;

        for (int step = 0; step <= _options.MaxFinePanSteps;)
        {
            var frame = await CaptureRequiredAsync(ct).ConfigureAwait(false);
            var tpl = GetScopedTemplate(mapKey, frame.Viewport, isMaxZoom: true);
            var det = _nameplateDetector.Detect(frame.Image, isMaxZoom: true, tpl, _options.ExpectedPlayerName);
            if (det.State != NameplateState.InView)
            {
                Serilog.Log.Information("Localization:MaxMiss step={Step} rec={Rec} state={State} dir={Dir} minAnchor={MinAnchor} canFallback={Fallback}",
                    step, recoverySteps, det.State, det.OffScreenDirection, minAnchor, canFallback);
                using (frame)
                {
                    if (det.State == NameplateState.OffScreen && det.OffScreenDirection is { } dir && recoverySteps < 6)
                    {
                        // Blind pans consume budget but provide no evidence for the radial pointer's minor axis.
                        stalledPans = PointerStalled(previousPointer, det.LabelCenter) ? stalledPans + 1 : 0;
                        if (stalledPans < 2)
                        {
                            if ((previousPointer is null || stalledPans > 0) && minAnchor is { } min)
                                dir = ConstrainEdgePan(min, dir, _options.MinSafeBox);
                            KeyMask dirKeys = DirectionToKeys(dir.X, dir.Y);
                            bool reversed = (previousRecoveryDir is { } prevDir && (dir.X * prevDir.X + dir.Y * prevDir.Y) < -0.5)
                                || IsOppositeVertical(lastKeyY, dirKeys)
                                || IsOppositeHorizontal(lastKeyX, dirKeys);
                            if (reversed)
                            {
                                recoveryPanMs = Math.Max(30, recoveryPanMs / 2);
                                hadReversal = true;
                            }
                            previousRecoveryDir = dir;
                            previousPointer = det.LabelCenter;
                            if ((dirKeys & (KeyMask.A | KeyMask.D)) != KeyMask.None) lastKeyX = dirKeys & (KeyMask.A | KeyMask.D);
                            if ((dirKeys & (KeyMask.W | KeyMask.S)) != KeyMask.None) lastKeyY = dirKeys & (KeyMask.W | KeyMask.S);
                            recoverySteps++;
                            await PanByDirectionAsync(dir.X, dir.Y, TimeSpan.FromMilliseconds(recoveryPanMs), isMaxZoom: true, ct, odometry).ConfigureAwait(false);
                            continue;
                        }
                        Serilog.Log.Information("Localization:MaxPointerStalled rec={Rec} canFallback={Fallback}", recoverySteps, canFallback);
                    }

                    // If the nameplate is missing at MAX zoom (either edge-clamped at MIN zoom, clipped
                    // under a HUD corner, or minAnchor was a false positive inside MinSafeBox), pan toward
                    // an edge-clamped MIN anchor or immediately sweep corner/left unclip directions.
                    if (det.State == NameplateState.NotFound && recoverySteps < 4)
                    {
                        previousPointer = null;
                        double dx = 0.0, dy = 0.0;
                        if (minAnchor is { } anchor && !IsInside(_options.MinSafeBox, anchor))
                        {
                            double ex = anchor.X - _options.TargetCenter.X;
                            double ey = anchor.Y - _options.TargetCenter.Y;
                            double absX = Math.Abs(ex);
                            double absY = Math.Abs(ey);
                            double scale = Math.Max(1e-6, Math.Max(absX, absY));
                            dx = absX >= absY * 0.85 ? ex / scale : 0.0;
                            dy = absY >= absX * 0.85 ? ey / scale : 0.0;
                        }
                        else
                        {
                            // Sweep top-left and left first (coastal nameplates often clip at the left edge/top-left HUD).
                            (dx, dy) = (recoverySteps % 4) switch
                            {
                                0 => (-0.707, -0.707),
                                1 => (-1.0, 0.0),
                                2 => (0.707, -0.707),
                                _ => (-0.707, 0.707)
                            };
                        }
                        recoverySteps++;
                        await PanByDirectionAsync(dx, dy, TimeSpan.FromMilliseconds(110), isMaxZoom: true, ct, odometry).ConfigureAwait(false);
                        continue;
                    }

                    if (!canFallback)
                        throw NameplateFailure(frame, true, det, "player nameplate lost at max zoom after fallback.");
                    return null;
                }
            }

            previousPointer = null;
            UpdateTemplateCache(mapKey, frame.Viewport, isMaxZoom: true, frame.Image, det);
            // Only accept early after a reversal if the nameplate is well away from all four screen edges.
            bool usableAfterReversal = hadReversal &&
                det.Anchor.X is >= 0.26 and <= 0.74 &&
                det.Anchor.Y is >= 0.22 and <= 0.60;
            if (IsInside(_options.MaxSafeBox, det.Anchor) || usableAfterReversal || step == _options.MaxFinePanSteps)
                return (frame, det);

            double errX = det.Anchor.X - _options.TargetCenter.X;
            double errY = det.Anchor.Y - _options.TargetCenter.Y;
            bool panX = Math.Abs(errX) >= Math.Abs(errY);
            KeyMask fineKey = panX ? (errX > 0 ? KeyMask.D : KeyMask.A) : (errY > 0 ? KeyMask.S : KeyMask.W);
            if (panX)
            {
                if (IsOppositeHorizontal(lastKeyX, fineKey))
                {
                    fineDampingX = Math.Max(0.25, fineDampingX * 0.5);
                    recoveryPanMs = Math.Max(30, recoveryPanMs / 2);
                    hadReversal = true;
                }
                lastKeyX = fineKey;
            }
            else
            {
                if (IsOppositeVertical(lastKeyY, fineKey))
                {
                    fineDampingY = Math.Max(0.25, fineDampingY * 0.5);
                    recoveryPanMs = Math.Max(30, recoveryPanMs / 2);
                    hadReversal = true;
                }
                lastKeyY = fineKey;
            }

            frame.Dispose();
            await PanTowardCenterAsync(det.Anchor, isMaxZoom: true, ct, damping: panX ? fineDampingX : fineDampingY, odometry: odometry).ConfigureAwait(false);
            step++;
        }
        throw Failure(LocalizationFailure.CenteringBudgetExceeded, "No maximum-zoom pan steps available.");
    }

    internal static Uv ConstrainEdgePan(Uv min, Uv dir, UvRect safe)
    {
        if (min.Y >= safe.Top && min.Y <= safe.Bottom &&
            ((min.X < safe.Left && dir.X < -0.25) || (min.X > safe.Right && dir.X > 0.25)))
            return new Uv(dir.X, 0);
        if (min.X >= safe.Left && min.X <= safe.Right &&
            ((min.Y < safe.Top && dir.Y < -0.25) || (min.Y > safe.Bottom && dir.Y > 0.25)))
            return new Uv(0, dir.Y);
        return dir;
    }

    internal static int ComputePanHoldMs(
        double errorUv,
        bool isVertical,
        bool isMaxZoom,
        double damping = 1.0,
        int maxHoldMs = -1)
    {
        // Empirically calibrated to M-map camera pan rate:
        // At max zoom, 35ms W/S moves ~21% screen height and 55ms moves ~28%; 100ms moves ~48%.
        // Keeping gainY=190ms/UV and cap=110ms guarantees a single centering step stays well within
        // the visible viewport height (0.70) and cannot fling an in-view nameplate off-screen.
        double gainMs = isMaxZoom
            ? (isVertical ? 190.0 : 280.0)
            : (isVertical ? 230.0 : 300.0);
        int defaultMaxMs = isMaxZoom ? 110 : 140;
        int capMs = maxHoldMs > 0 ? Math.Min(maxHoldMs, defaultMaxMs) : defaultMaxMs;
        int minMs = Math.Min(20, capMs);
        int raw = (int)Math.Round(Math.Abs(errorUv) * gainMs * Math.Clamp(damping, 0.25, 1.0));
        return Math.Clamp(raw, minMs, capMs);
    }

    private static KeyMask DirectionToKeys(double dx, double dy)
    {
        KeyMask keys = KeyMask.None;
        if (dx > 0.25) keys |= KeyMask.D; else if (dx < -0.25) keys |= KeyMask.A;
        if (dy > 0.25) keys |= KeyMask.S; else if (dy < -0.25) keys |= KeyMask.W;
        return keys == KeyMask.None ? KeyMask.W : keys;
    }

    private static bool IsOppositeVertical(KeyMask prev, KeyMask next) =>
        (prev.HasFlag(KeyMask.W) && next.HasFlag(KeyMask.S)) ||
        (prev.HasFlag(KeyMask.S) && next.HasFlag(KeyMask.W));

    private static bool IsOppositeHorizontal(KeyMask prev, KeyMask next) =>
        (prev.HasFlag(KeyMask.A) && next.HasFlag(KeyMask.D)) ||
        (prev.HasFlag(KeyMask.D) && next.HasFlag(KeyMask.A));

    private async Task<KeyMask> PanTowardCenterAsync(
        Uv pos, bool isMaxZoom, CancellationToken ct, int maxHoldMs = -1, double damping = 1.0, MapPanOdometry? odometry = null)
    {
        double ex = pos.X - _options.TargetCenter.X;
        double ey = pos.Y - _options.TargetCenter.Y;
        KeyMask key;
        int ms;
        if (Math.Abs(ex) >= Math.Abs(ey))
        {
            ms = ComputePanHoldMs(ex, isVertical: false, isMaxZoom: isMaxZoom, damping: damping, maxHoldMs: maxHoldMs);
            key = ex > 0 ? KeyMask.D : KeyMask.A;
        }
        else
        {
            ms = ComputePanHoldMs(ey, isVertical: true, isMaxZoom: isMaxZoom, damping: damping, maxHoldMs: maxHoldMs);
            key = ey > 0 ? KeyMask.S : KeyMask.W;
        }
        var hold = TimeSpan.FromMilliseconds(ms);
        await _input.HoldAsync(key, hold, ct).ConfigureAwait(false);
        odometry?.RecordPan(key, hold, isMaxZoom);
        await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
        return key;
    }

    private async Task<KeyMask> PanByDirectionAsync(
        double dx, double dy, TimeSpan hold, bool isMaxZoom, CancellationToken ct, MapPanOdometry? odometry = null)
    {
        KeyMask keys = DirectionToKeys(dx, dy);
        await _input.HoldAsync(keys, hold, ct).ConfigureAwait(false);
        odometry?.RecordPan(keys, hold, isMaxZoom);
        await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
        return keys;
    }

    private async Task RestoreMapClosedAsync(bool gridToggleActive, CancellationToken ct)
    {
        if (gridToggleActive)
            await _input.ClickAsync(MapZoomReader.LoadGridTogglePoint, ct).ConfigureAwait(false);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await _input.HoldAsync(KeyMask.M, _options.KeyTap, ct).ConfigureAwait(false);
            if (_hudCheck is null) return;

            int hudHits = 0, mapHits = 0;
            bool sawHud = false;
            var interval = TimeSpan.FromMilliseconds(140);
            int polls = Math.Max(3, TransitionPolls(interval));
            for (int i = 0; i < polls; i++)
            {
                await _delayAsync(interval, ct).ConfigureAwait(false);
                using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
                if (frame is null || frame.Image.Empty())
                {
                    hudHits = mapHits = 0;
                    continue;
                }
                if (_hudCheck(frame.Image))
                {
                    sawHud = true;
                    if (++hudHits >= 2) return;
                    continue;
                }
                hudHits = 0;
                // Only the last three frames of the fade window may authorize another toggle.
                if (attempt == 0 && !sawHud && i >= polls - 3 && _zoomReader.IsMapOpen(frame.Image)
                    && Cv2.Mean(frame.Image).Val1 > 10)
                    mapHits++;
            }
            if (mapHits < 3) break;
        }
        throw Failure(LocalizationFailure.HudNotRestored, "3D HUD not restored after closing M map.");
    }

    // The M-map camera views the island at an oblique angle (~27 deg from vertical, Y/X aspect ~0.89).
    // Elevated plateaus project northward on the stitched atlas relative to the orthogonal NavGrid
    // (~0.765 cells per elevation layer: ~0.0 cells on Layer 0, ~1.53 cells on Layer 2).
    internal const double ElevationParallaxCellsPerLayer = 0.765;

    internal (GridPoint Point, int? Layer, double? ElevationM) ResolveWithElevationParallax(
        INavGridProvider grid, GridPoint rawPoint, bool usedPerspectiveGrid, GridPoint? prior)
    {
        var (rawLayer, rawElev) = ResolveLayer(grid, rawPoint);
        if (usedPerspectiveGrid || rawLayer is null)
            return (rawPoint, rawLayer, rawElev);

        int rawCol = (int)Math.Round(rawPoint.Col);
        int rawRow = (int)Math.Round(rawPoint.Row);
        var rawCells = grid.At(rawCol, rawRow);
        int effectiveLayer = rawCells.Length == 1
            ? Math.Max(rawCells[0].Id.Layer, rawCells[0].BankLayer ?? rawCells[0].Id.Layer)
            : rawLayer.Value;

        // If the player stands on the very north rim of a Layer 2/3 plateau, oblique northward parallax
        // can project their anchor onto the unwalkable Cliff face directly north of the plateau even on a Start fix
        // (prior == null). Since a player cannot stand inside a cliff wall, lift onto the matching walkable plateau.
        if (rawCells.Length == 1 && rawCells[0].Surface == Surface.Blocked && rawCells[0].Tags.HasFlag(Region.Cliff))
        {
            for (int candLayer = 3; candLayer >= 1; candLayer--)
            {
                var lifted = new GridPoint(rawPoint.Col, rawPoint.Row + candLayer * ElevationParallaxCellsPerLayer);
                int lRow = (int)Math.Round(lifted.Row);
                if (lRow < 0 || lRow >= grid.Metadata.Spec.Height) continue;
                var lCells = grid.At(rawCol, lRow);
                if (lCells.Length == 1 && lCells[0].Id.Layer == candLayer &&
                    lCells[0].Surface is Surface.Clear or Surface.Buffer or Surface.SupportedEdge &&
                    !lCells[0].Tags.HasFlag(Region.Cliff))
                {
                    return (lifted, lCells[0].Id.Layer, lCells[0].ElevationM);
                }
            }
        }

        // If the player stands on the very north rim of a Layer 2 plateau, the northward projection
        // can land on Layer 0/1 cells just north of the cliff. Only lift when prior is already on that plateau.
        if (effectiveLayer == 0 && prior is { } p && p.Row > rawPoint.Row + 0.8)
        {
            int pCol = Math.Clamp((int)Math.Round(p.Col), 0, grid.Metadata.Spec.Width - 1);
            int pRow = Math.Clamp((int)Math.Round(p.Row), 0, grid.Metadata.Spec.Height - 1);
            var pCells = grid.At(pCol, pRow);
            if (pCells.Length == 1 && pCells[0].Id.Layer > 0)
            {
                int candLayer = pCells[0].Id.Layer;
                var lifted = new GridPoint(rawPoint.Col, rawPoint.Row + candLayer * ElevationParallaxCellsPerLayer);
                int lRow = (int)Math.Round(lifted.Row);
                if (lRow >= 0 && lRow < grid.Metadata.Spec.Height)
                {
                    var lCells = grid.At(rawCol, lRow);
                    if (lCells.Length == 1 && lCells[0].Id.Layer == candLayer)
                        return (lifted, lCells[0].Id.Layer, lCells[0].ElevationM);
                }
            }
        }

        if (effectiveLayer <= 0)
            return (rawPoint, rawLayer, rawElev);

        var shifted = new GridPoint(rawPoint.Col, rawPoint.Row + effectiveLayer * ElevationParallaxCellsPerLayer);
        int sRow = (int)Math.Round(shifted.Row);
        if (sRow < 0 || sRow >= grid.Metadata.Spec.Height)
            return (rawPoint, rawLayer, rawElev);

        var shiftedCells = grid.At(rawCol, sRow);
        if (shiftedCells.Length == 1)
        {
            int shiftedEffective = Math.Max(shiftedCells[0].Id.Layer, shiftedCells[0].BankLayer ?? shiftedCells[0].Id.Layer);
            if (shiftedEffective >= effectiveLayer)
                return (shifted, shiftedCells[0].Id.Layer, shiftedCells[0].ElevationM);
        }

        return (rawPoint, rawLayer, rawElev);
    }

    private (int? Layer, double? ElevationM) ResolveLayer(INavGridProvider grid, GridPoint pt)
    {
        int col = (int)Math.Round(pt.Col);
        int row = (int)Math.Round(pt.Row);
        if (col < 0 || col >= grid.Metadata.Spec.Width || row < 0 || row >= grid.Metadata.Spec.Height)
            throw Failure(LocalizationFailure.OutOfBounds, $"Registered point ({pt.Col:F2},{pt.Row:F2}) is out of grid bounds.");

        var cells = grid.At(col, row);
        if (cells.Length == 0)
            throw Failure(LocalizationFailure.OutOfBounds, $"No cell metadata at ({col},{row}).");
        if (cells.Length > 1)
            throw Failure(LocalizationFailure.AmbiguousLayer, $"Multiple layers exist at ({col},{row}); refusing to guess layer.");
        return (cells[0].Id.Layer, cells[0].ElevationM);
    }

    private Mat? GetScopedTemplate(MapKey map, NormalizedViewport vp, bool isMaxZoom) =>
        _cachedPlateScope == (map, vp.Width, vp.Height, isMaxZoom) ? _cachedPlateTemplate : null;

    private void UpdateTemplateCache(MapKey map, NormalizedViewport vp, bool isMaxZoom, Mat frameBgr, CnNameplateDetection det)
    {
        if (det.IsTemplateRecovery || det.State != NameplateState.InView) return;
        var extracted = CnNameplateDetector.ExtractTemplateForCaching(frameBgr, det);
        if (extracted is null) return;
        _cachedPlateTemplate?.Dispose();
        _cachedPlateTemplate = extracted;
        _cachedPlateScope = (map, vp.Width, vp.Height, isMaxZoom);
    }

    private int TransitionPolls(TimeSpan interval) => (int)Math.Ceiling(_options.TransitionTimeout.TotalMilliseconds /
        (interval > TimeSpan.Zero ? interval.TotalMilliseconds : 80));

    private async Task<bool> WaitForFramesAsync(Func<Mat, bool> predicate, int requiredHits, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + (long)_options.TransitionTimeout.TotalMilliseconds;
        int hits = 0;
        // Keep a poll cap even with a zero-delay replay clock.
        for (int i = 0; i < TransitionPolls(_options.PollInterval) && Environment.TickCount64 < deadline; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            hits = frame is not null && !frame.Image.Empty() && predicate(frame.Image) ? hits + 1 : 0;
            if (hits >= requiredHits) return true;
            await _delayAsync(_options.PollInterval, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<CapturedFrame> CaptureRequiredAsync(CancellationToken ct)
    {
        var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
        return frame ?? throw Failure(LocalizationFailure.MapOpenFailed, "Capture frame unavailable.");
    }

    private static bool IsInside(UvRect box, Uv pt) =>
        pt.X >= box.Left && pt.X <= box.Right && pt.Y >= box.Top && pt.Y <= box.Bottom;
}
