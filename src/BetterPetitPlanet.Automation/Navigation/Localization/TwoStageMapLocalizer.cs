using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Localization;

public enum MapLocalizeStage
{
    Quiescent,
    Open,
    MinConfirmed,
    MinNameplateFound,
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

public sealed partial class TwoStageMapLocalizer : IPositionFixProvider, IDisposable
{
    internal const double ElevationParallaxCellsPerLayer = 0.765;

    private readonly INavInput _input;
    private readonly INavFrameSource _frames;
    private readonly MapZoomReader _zoomReader;
    private readonly PlayerNameplateDetector _nameplateDetector;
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
    private MapPanOdometry? _activeOdometry;

    public TwoStageMapLocalizer(
        INavInput input,
        INavFrameSource frames,
        MapZoomReader zoomReader,
        PlayerNameplateDetector nameplateDetector,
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

    private LocalizationException NameplateFailure(CapturedNavFrame frame, bool isMaxZoom, PlayerNameplateDetection detection, string message)
    {
        Trace.TraceWarning("LocalizationNameplateNotFound MaxZoom={0} Frame={1}x{2} Candidates={3}",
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

        if (!grid.Metadata.SupportsMapUI || grid.Metadata.Atlas is not { } atlasMeta)
            throw Failure(LocalizationFailure.MapUIUnsupported, "Map does not support M-map localization.");

        using var atlasBGR = _atlasLoader(atlasMeta);
        if (atlasBGR is null || atlasBGR.Empty())
            throw Failure(LocalizationFailure.ProjectionMissing, "Atlas image could not be loaded.");

        var previousMode = _input.Mode;
        bool openedByUs = false;
        bool gridToggleActive = false;
        Exception? failure = null;

        try
        {
            if (_hudCheck is not null && !await WaitForFramesAsync(_hudCheck, 2, ct).ConfigureAwait(false))
            {
                bool mapLingering = false;
                using (var checkFrame = await _frames.CaptureAsync(ct).ConfigureAwait(false))
                {
                    if (checkFrame is not null && !checkFrame.Image.Empty())
                        mapLingering = _zoomReader.IsMapOpen(checkFrame.Image);
                }
                if (mapLingering)
                {
                    Trace.TraceWarning("Localization: lingering map detected before open; dismissing via Cancel.");
                    await _input.HoldAsync(KeyMask.Esc, _options.KeyTap, ct).ConfigureAwait(false);
                    await _delayAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                    if (!await WaitForFramesAsync(_hudCheck, 2, ct).ConfigureAwait(false))
                        throw Failure(LocalizationFailure.MapOpenFailed, "3D HUD not confirmed before opening M map.");
                }
                else
                {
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
                Trace.TraceWarning("Localization: M map did not open on first press; retrying once.");
                await _delayAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
                await _input.HoldAsync(KeyMask.M, _options.KeyTap, ct).ConfigureAwait(false);
                if (!await WaitForFramesAsync(_zoomReader.IsMapOpen, 1, ct).ConfigureAwait(false))
                    throw Failure(LocalizationFailure.MapOpenFailed, "M map did not open.");
            }
            openedByUs = true;
            _activeOdometry = new MapPanOdometry(grid.Metadata.Spec);
            LastPanOdometry = _activeOdometry;
            LastSearchBounds = null;
            _lastStages.Add(MapLocalizeStage.Open);

            int fallbacksUsed = 0;
            while (true)
            {
                await SeekZoomEndpointAsync(toMax: false, ct).ConfigureAwait(false);
                _lastStages.Add(MapLocalizeStage.MinConfirmed);

                Uv? minAnchor = await CenterNameplateAtMinAsync(grid.Metadata, prior, ct).ConfigureAwait(false);

                await SeekZoomEndpointAsync(toMax: true, ct).ConfigureAwait(false);
                _lastStages.Add(MapLocalizeStage.MaxConfirmed);

                var maxHit = await AcquireAndFineCenterAtMaxAsync(grid.Metadata.Key, minAnchor, fallbacksUsed < _options.MaxFallbackToMin, ct).ConfigureAwait(false);
                if (maxHit is null)
                {
                    fallbacksUsed++;
                    continue;
                }

                using var initialFrame = maxHit.Value.Frame;
                var maxFrame = initialFrame;
                var detection = maxHit.Value.Detection;
                _lastStages.Add(MapLocalizeStage.MaxFineCentered);

                var projCacheKey = (grid.Metadata.Key, maxFrame.Viewport.Width, maxFrame.Viewport.Height);
                MaxZoomProjection? projection = _calibratedProjections.TryGetValue(projCacheKey, out var cachedProj)
                    ? cachedProj
                    : _projectionResolver(grid.Metadata.Key, maxFrame.Viewport);

                GridPoint? atlasPrior = ComputeAtlasPrior(grid, prior);
                double? maxPriorRadiusCells = atlasPrior.HasValue
                    ? reason switch
                    {
                        FixReason.LongDistance or FixReason.KeyTarget => 14.0,
                        FixReason.Recovery => 24.0,
                        _ => null
                    }
                    : null;

                var anchorUv = new Uv(detection.Anchor.X, detection.Anchor.Y);
                var labelBox = new UvRect(detection.LabelBox.Left, detection.LabelBox.Top, detection.LabelBox.Right, detection.LabelBox.Bottom);
                MapSearchBounds? searchBounds = _activeOdometry?.BuildSearchBounds(anchorUv, isMaxZoom: true, _options.TargetCenter);
                LastSearchBounds = searchBounds;

                async Task<PositionFix> CalibrateViaLoadGridAsync()
                {
                    var toggleUv = new Uv(MapZoomReader.LoadGridTogglePoint.X, MapZoomReader.LoadGridTogglePoint.Y);
                    await _input.ClickAsync(toggleUv, ct).ConfigureAwait(false);
                    gridToggleActive = true;
                    await _delayAsync(_options.LoadGridWait, ct).ConfigureAwait(false);
                    using var gridFrame = await CaptureRequiredAsync(ct).ConfigureAwait(false);
                    await _input.ClickAsync(toggleUv, ct).ConfigureAwait(false);
                    gridToggleActive = false;

                    AtlasRegistration.TryCalibrateProjectionFromGridDiff(maxFrame.Image, gridFrame.Image, grid.Metadata.Key, atlasMeta, out var calibrated);
                    var scale = calibrated ?? projection
                        ?? throw Failure(LocalizationFailure.ProjectionMissing, "No calibrated max-zoom projection for viewport.");
                    RegistrationResult registration;
                    bool recoveredDrift = false;
                    try
                    {
                        var coarse = _registration.Register(maxFrame.Image, atlasBGR, atlasMeta, scale, anchorUv, labelBox, null, atlasPrior, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: searchBounds);

                        bool fitted = AtlasRegistration.TryFitGridDiff(maxFrame.Image, gridFrame.Image, uv =>
                            _registration.Register(maxFrame.Image, atlasBGR, atlasMeta, scale, uv, labelBox, null, coarse.Point, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: searchBounds).Point,
                            out var gridFit);
                        registration = fitted && gridFit is not null
                            ? _registration.Register(maxFrame.Image, atlasBGR, atlasMeta, scale, anchorUv, labelBox, gridFit, atlasPrior, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: searchBounds)
                            : coarse;
                    }
                    catch (LocalizationException weak) when (weak.Failure == LocalizationFailure.WeakTexture)
                    {
                        bool IsPlausiblePlayerCell(int col, int row)
                        {
                            foreach (var cell in grid.At(col, row))
                                if (!cell.Tags.HasFlag(Region.Ocean) || cell.Surface != Surface.Blocked)
                                    return true;
                            return false;
                        }

                        bool Resolve(GridPoint? priorCell, double? maxPriorRadiusCells, out RegistrationResult? result) =>
                            _registration.TryResolveFromGridDiff(maxFrame.Image, gridFrame.Image, atlasBGR, atlasMeta,
                                scale, anchorUv, labelBox, priorCell, maxPriorRadiusCells, searchBounds, out result,
                                grid.Metadata.Spec, IsPlausiblePlayerCell);

                        if (!Resolve(atlasPrior, maxPriorRadiusCells, out var resolved))
                        {
                            if (!atlasPrior.HasValue || !maxPriorRadiusCells.HasValue ||
                                !Resolve(priorCell: null, maxPriorRadiusCells: null, out resolved))
                                throw;
                            recoveredDrift = true;
                        }
                        registration = resolved!;
                    }
                    if (calibrated is not null)
                        _calibratedProjections[projCacheKey] = calibrated;
                    return Finish(registration, allowLargeJump: recoveredDrift);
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
                            Trace.TraceWarning("LocalizationRejectedJump Reason={0} Jump={1:F1} Max={2:F0} Score={3:F3}",
                                reason, jump, maxJump, reg.Score);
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
                    try
                    {
                        var globalReg = _registration.Register(
                            maxFrame.Image, atlasBGR, atlasMeta, activeProj,
                            anchorUv, labelBox, null,
                            priorCell: null, minScore: 0.72, minPeakMargin: 0.08, maxPriorRadiusCells: null, searchBounds: searchBounds);
                        Trace.TraceWarning("LocalizationStrictGlobalRecovery Point=({0:F1},{1:F1}) Score={2:F3} Margin={3:F3}",
                            globalReg.Point.Col, globalReg.Point.Row, globalReg.Score, globalReg.SecondPeakMargin);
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
                            return Finish(_registration.Register(maxFrame.Image, atlasBGR, atlasMeta, projection, anchorUv, labelBox, null, atlasPrior, maxPriorRadiusCells: maxPriorRadiusCells, searchBounds: searchBounds));
                        }
                        catch (LocalizationException ex) when (ex.Failure == LocalizationFailure.ProjectionMissing)
                        {
                            // Recover a stale projection using the load grid below.
                        }
                    }
                    return await CalibrateViaLoadGridAsync().ConfigureAwait(false);
                }
                catch (LocalizationException ex) when (ex.Failure == LocalizationFailure.WeakTexture)
                {
                    Trace.TraceWarning("LocalizationWeakTexture Frame={0} Detail={1}", maxFrame.FrameId, ex.Message);
                    bool alreadyCentered = anchorUv.X is >= 0.35 and <= 0.65 && anchorUv.Y is >= 0.25 and <= 0.58;
                    if (!alreadyCentered)
                    {
                        await PanTowardCenterAsync(anchorUv, true, ct, maxHoldMs: 35).ConfigureAwait(false);
                        using var retry = await CaptureRequiredAsync(ct).ConfigureAwait(false);
                        if (retry.Image.Size() != initialFrame.Image.Size() || _zoomReader.Read(retry.Image).Endpoint != MapZoomEndpoint.Max)
                            throw Failure(LocalizationFailure.ZoomUnconfirmed, "Max zoom lost after registration pan.");
                        maxFrame = retry;
                        detection = _nameplateDetector.Detect(retry.Image, true, GetScopedTemplate(grid.Metadata.Key, retry.Viewport, true), _options.ExpectedPlayerName);
                        if (detection.State != NameplateState.InView)
                            throw NameplateFailure(retry, true, detection, "player nameplate lost after registration pan.");
                        anchorUv = new Uv(detection.Anchor.X, detection.Anchor.Y);
                        labelBox = new UvRect(detection.LabelBox.Left, detection.LabelBox.Top, detection.LabelBox.Right, detection.LabelBox.Bottom);
                        searchBounds = _activeOdometry?.BuildSearchBounds(anchorUv, isMaxZoom: true, _options.TargetCenter);
                        LastSearchBounds = searchBounds;
                        try
                        {
                            return await CalibrateViaLoadGridAsync().ConfigureAwait(false);
                        }
                        catch (LocalizationException retryError) when (retryError.Failure == LocalizationFailure.WeakTexture)
                        {
                            if (TryStrictGlobalRecovery(out var recovered) && recovered is not null)
                                return recovered;
                            throw;
                        }
                    }
                    try
                    {
                        return await CalibrateViaLoadGridAsync().ConfigureAwait(false);
                    }
                    catch (LocalizationException retryError) when (retryError.Failure == LocalizationFailure.WeakTexture)
                    {
                        if (TryStrictGlobalRecovery(out var recovered) && recovered is not null)
                            return recovered;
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
                if (failure is LocalizationException detection && CanDefer(reason, detection))
                {
                    ct.ThrowIfCancellationRequested();
                    throw Failure(LocalizationFailure.HUDNotRestored, $"Map cleanup after {detection.Failure}: {ex.Message}");
                }
                Trace.TraceWarning("MapCleanupAfterLocalizationFailure Error={0}", ex.Message);
            }
            finally
            {
                _input.Mode = previousMode;
            }
        }
    }

    private static GridPoint? ComputeAtlasPrior(INavGridProvider grid, GridPoint? prior)
    {
        if (prior is not { } pr) return null;
        int pc = Math.Clamp((int)Math.Round(pr.Col), 0, grid.Metadata.Spec.Width - 1);
        int prow = Math.Clamp((int)Math.Round(pr.Row), 0, grid.Metadata.Spec.Height - 1);
        var pcells = grid.At(pc, prow);
        if (pcells.Length == 1)
        {
            int pLayer = Math.Max(pcells[0].Id.Layer, pcells[0].BankLayer ?? pcells[0].Id.Layer);
            if (pLayer > 0)
                return new GridPoint(pr.Col, pr.Row - pLayer * ElevationParallaxCellsPerLayer);
        }
        return prior;
    }

    private async Task SeekZoomEndpointAsync(bool toMax, CancellationToken ct)
    {
        double? prev = null;
        int detents = 0, unreadable = 0;
        var scrollPoint = new Uv(MapZoomReader.MapCenterScrollPoint.X, MapZoomReader.MapCenterScrollPoint.Y);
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
                await _input.ScrollAsync(scrollPoint, toMax ? 1 : -1, _options.ScrollSpacing, ct).ConfigureAwait(false);
                detents++;
            }
            await _delayAsync(_options.PollInterval, ct).ConfigureAwait(false);
        }
        throw Failure(LocalizationFailure.ZoomUnconfirmed, toMax ? "Max zoom not confirmed on two frames." : "Min zoom not confirmed on two frames.");
    }

    private async Task RestoreMapClosedAsync(bool gridToggleActive, CancellationToken ct)
    {
        if (gridToggleActive)
            await _input.ClickAsync(new Uv(MapZoomReader.LoadGridTogglePoint.X, MapZoomReader.LoadGridTogglePoint.Y), ct).ConfigureAwait(false);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await _input.HoldAsync(KeyMask.M, _options.KeyTap, ct).ConfigureAwait(false);
            if (_hudCheck is null) return;

            int hudHits = 0, mapHits = 0;
            bool sawHUD = false;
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
                    sawHUD = true;
                    if (++hudHits >= 2) return;
                    continue;
                }
                hudHits = 0;
                if (attempt == 0 && !sawHUD && i >= polls - 3 && _zoomReader.IsMapOpen(frame.Image)
                    && Cv2.Mean(frame.Image).Val1 > 10)
                    mapHits++;
            }
            if (mapHits < 3) break;
        }
        throw Failure(LocalizationFailure.HUDNotRestored, "3D HUD not restored after closing M map.");
    }

    public (GridPoint Point, int? Layer, double? ElevationM) ResolveWithElevationParallax(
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
}
