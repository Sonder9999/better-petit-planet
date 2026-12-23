using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Localization;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Recovery;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Runtime;

/// <summary>
/// Production INavigationService wiring IIslandCacheSession (via INavMapSource),
/// ICaptureHub, IInputArbiter, IGameWindowMonitor, VisionOverrides, and IUnstuckService.
/// </summary>
public sealed class NavigationService(
    INavMapSource mapSource,
    ICaptureHub capture,
    IInputArbiter inputArbiter,
    IGameWindowMonitor windows,
    IConfigService config,
    VisionOverrides vision,
    IUnstuckService unstuck,
    TimeProvider clock) : INavigationService
{
    private readonly List<(string Consumer, NavigationLiveSnapshot Snapshot)> _activeSnapshots = [];
    private volatile NavigationLiveSnapshot? _latest;
    public event Action<NavigationLiveSnapshot>? SnapshotUpdated;
    public NavigationLiveSnapshot? LatestSnapshot => _latest;

    private void PublishSnapshot(string consumer, NavigationLiveSnapshot snapshot)
    {
        // A temporary localization session can finish while a patrol still owns a route.
        lock (_activeSnapshots)
        {
            int index = _activeSnapshots.FindIndex(item => item.Consumer == consumer);
            if (index >= 0) _activeSnapshots.RemoveAt(index);
            else if (snapshot.State != NavigationLiveState.Initializing) return;
            if (snapshot.IsActive) _activeSnapshots.Add((consumer, snapshot));
            if (_activeSnapshots.Count > 0) snapshot = _activeSnapshots[^1].Snapshot;
            if (ReferenceEquals(_latest, snapshot)) return;
            _latest = snapshot;
        }
        foreach (Action<NavigationLiveSnapshot> handler in SnapshotUpdated?.GetInvocationList() ?? [])
        {
            try { handler(snapshot); }
            catch (Exception error) { Trace.TraceWarning("NavigationObserverFailed Error={0}", error.GetType().Name); }
        }
    }

    public async Task<INavigationSession> CreateSessionAsync(NavigationSessionOptions? options = null, CancellationToken ct = default)
    {
        var opts = options ?? new NavigationSessionOptions();
        var grid = await mapSource.LoadAsync(opts.AtlasDirectory, ct).ConfigureAwait(false);
        if (opts.LocalizeOnStart && (!grid.Metadata.SupportsMapUI || grid.Metadata.Atlas is null))
            throw new LocalizationException(LocalizationFailure.MapUIUnsupported,
                "Initial localization requires an aligned map scan.");
        var cfg = config.Config;
        var camera = cfg.Navigation.Camera.Sanitize();
        double anchorMeters = opts.AnchorIntervalMeters ?? cfg.Navigation.AnchorIntervalMeters;
        var profile = MotionProfile.FromCalibration(camera, anchorMeters);
        var thresholds = vision.Current;

        var navInput = new NavigationInputAdapter(inputArbiter, windows, camera, clock, opts.OwnerId);
        var navFrames = new NavigationCaptureAdapter(capture, windows, clock);
        var zoomReader = new MapZoomReader(thresholds);
        var nameplate = new PlayerNameplateDetector(ocr: null, color: cfg.MapScanner.NameplateColor, thresholds: thresholds);
        var registration = new AtlasRegistration();

        static Mat? LoadAtlas(Atlas atlas)
        {
            if (string.IsNullOrWhiteSpace(atlas.ImagePath) || !File.Exists(atlas.ImagePath))
                return null;
            var mat = Cv2.ImDecode(File.ReadAllBytes(atlas.ImagePath), ImreadModes.Color);
            if (mat.Empty()) { mat.Dispose(); return null; }
            return mat;
        }

        var localizer = new TwoStageMapLocalizer(
            navInput,
            navFrames,
            zoomReader,
            nameplate,
            registration,
            LoadAtlas,
            (mapKey, vp) => grid.Metadata.Atlas is { } atlas
                ? AtlasRegistration.BuildAspectNormalizedDefaultProjection(mapKey, vp, atlas)
                : null,
            hudCheck: frame => SceneStateDetector.HasWorldHUD(frame, thresholds),
            options: new TwoStageMapLocalizerOptions
            {
                ExpectedPlayerName = cfg.Navigation.ExpectedPlayerName,
                ToggleLoadGridForCalibration = cfg.Navigation.ToggleLoadGridForCalibration
            },
            delayAsync: (d, token) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, clock, token));

        var overlay = new SessionObstacleOverlay(grid, persistencePath: opts.ObstaclePersistencePath,
            confirmationCount: cfg.Navigation.ObstacleConfirmationCount);
        long nowMs = Environment.TickCount64;
        var initialState = new TwinState(double.NaN, double.NaN, 0, double.NaN, 0, 0, 0, KeyMask.None, 0, 0);
        var initialFrame = new TwinFrame(0, nowMs, initialState, MotionPhase.Idle,
            PositionValid: false, BodyKnown: false, NorthTrusted: true, PitchLocked: false, OverlayVersion: overlay.Snapshot(nowMs).Version);
        var twin = new NavigationDigitalTwin(grid, profile, initialFrame);
        string captureConsumer = $"navigation.{Guid.NewGuid():N}";
        capture.AcquireSession(captureConsumer);
        var stabilityProbe = new FrameStabilityProbe(navFrames, cfg.Navigation);
        var session = new NavigationSession(grid, profile, twin, overlay, navInput, navFrames, localizer, unstuck,
            capture, captureConsumer, clock, snapshot => PublishSnapshot(captureConsumer, snapshot), stabilityProbe,
            TimeSpan.FromMilliseconds(cfg.Navigation.CameraSettleMaxMs));

        try
        {
            session.EmitSnapshot(NavigationLiveState.Initializing, "UI.Overlay.Nav.State.Initializing");
            // Ensure WGC has published at least one frame so capture.CurrentGeneration is initialized
            // before UnstuckService snapshots it (otherwise Generation 0 -> 1 triggers false WindowChanged).
            using (await navFrames.CaptureAsync(ct).ConfigureAwait(false)) { }
            if (navInput.IsPausedForFocus)
                await navInput.WaitForFocusAsync(ct).ConfigureAwait(false);
            if (opts.ResetNorthOnStart && grid.Metadata.SupportsRescue)
            {
                session.EmitSnapshot(NavigationLiveState.Recovering, "UI.Overlay.Nav.State.ResettingNorth");
                var northRes = await session.RecoverAsync(RescueIntent.NorthOnly, ct).ConfigureAwait(false);
                // A stationary phone or dialog can look like a converged pitch lock.
                if (!northRes.HUDRestored)
                    throw new LocalizationException(LocalizationFailure.HUDNotRestored,
                        $"North reset did not return to the world ({northRes.Reason}, {northRes.Text}).");
                if (northRes.Confirmed && northRes.Text != RescueText.Cooling)
                    Trace.TraceInformation("StartupNorthResetSucceeded Text={0}", northRes.Text);
                else
                    Trace.TraceWarning("StartupNorthResetSkipped Text={0} Confirmed={1} HUD={2} Reason={3}",
                        northRes.Text, northRes.Confirmed, northRes.HUDRestored, northRes.Reason);
            }
            if (opts.LockPitchOnStart)
                await session.LockPitchAsync(ct).ConfigureAwait(false);
            if (opts.LocalizeOnStart)
                await LocalizeInitialWithRetryAsync(session, navInput, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            try { session.EmitSnapshot(NavigationLiveState.Failed, "UI.Overlay.Nav.State.Failed"); }
            finally { await session.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    private async Task LocalizeInitialWithRetryAsync(NavigationSession session, NavigationInputAdapter navInput, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await session.LocalizeAsync(FixReason.Start, null, ct).ConfigureAwait(false);
                return;
            }
            catch (LocalizationException ex) when (attempt < 2 &&
                ex.Failure is LocalizationFailure.NameplateNotFound or LocalizationFailure.WeakTexture)
            {
                Trace.TraceWarning("InitialLocalizeRetry Attempt={0} Failure={1}", attempt + 1, ex.Failure);
                navInput.Mode = InputMode.World;
                await navInput.HoldAsync(attempt == 0 ? KeyMask.S : KeyMask.D, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(350), clock, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<PositionFix> LocalizeAsync(FixReason reason = FixReason.Start, GridPoint? prior = null, CancellationToken ct = default)
    {
        await using var session = await CreateSessionAsync(new NavigationSessionOptions
        {
            ResetNorthOnStart = false,
            LockPitchOnStart = false,
            LocalizeOnStart = false
        }, ct).ConfigureAwait(false);
        return await session.LocalizeAsync(reason, prior, ct).ConfigureAwait(false);
    }

    public async Task<RouteExecutionResult> NavigateToAsync(NavGoal goal, RoutePolicy? policy = null,
        Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default)
    {
        await using var session = await CreateSessionAsync(new NavigationSessionOptions
        {
            LockPitchOnStart = true,
            LocalizeOnStart = true
        }, ct).ConfigureAwait(false);
        return await session.NavigateToAsync(goal, policy, onArrival, ct).ConfigureAwait(false);
    }

    public async Task<bool> AlignHeadingAsync(double targetYawDeg, CancellationToken ct = default)
    {
        await using var session = await CreateSessionAsync(new NavigationSessionOptions
        {
            ResetNorthOnStart = false,
            LockPitchOnStart = false,
            LocalizeOnStart = true
        }, ct).ConfigureAwait(false);
        return await session.AlignHeadingAsync(targetYawDeg, ct).ConfigureAwait(false);
    }

    public Task<RescueResult> RecoverAsync(RescueIntent intent = RescueIntent.NorthOnly, CancellationToken ct = default) =>
        unstuck.UnstuckAsync(intent, ct);

    private sealed class NavigationSession : INavigationSession
    {
        private readonly MotionProfile _profile;
        private readonly NavigationDigitalTwin _twin;
        private readonly NavigationInputAdapter _input;
        private readonly NavigationCaptureAdapter _frames;
        private readonly TwoStageMapLocalizer _localizer;
        private readonly SpacePromptDetector _promptDetector;
        private readonly PitchLock _pitchLock;
        private readonly ReversibleCamera _camera;
        private readonly GroundMotion _groundMotion;
        private readonly RouteExecutor _executor;
        private readonly IUnstuckService _unstuck;
        private readonly ICaptureHub _capture;
        private readonly string _captureConsumer;
        private readonly TimeProvider _clock;
        private readonly Action<NavigationLiveSnapshot> _publish;
        private readonly List<GridPoint> _trail = [];
        private readonly List<ObservedFixMarker> _fixes = [];
        private ImmutableArray<GridPoint> _plannedPath = [];
        private ImmutableArray<CellId> _stepCells = [];
        private ImmutableArray<RadarTourNode> _tourNodes = [];
        private ImmutableArray<GridPoint> _tourPath = [];
        private RadarTourSummary? _tourSummary;
        private long _lastFixSeq = -1;
        private int _disposed;

        public INavGridProvider Grid { get; }
        public MotionProfile Profile => _profile;
        public INavigationDigitalTwin Twin => _twin;
        public IObstacleOverlay Overlay { get; }
        public int MapOpens => _executor.MapOpens + _localizer.MapOpenCount;
        public bool PitchLocked => _twin.Current.PitchLocked;
        public bool IsPausedForFocus => _groundMotion.IsPausedForFocus;

        public NavigationSession(
            INavGridProvider grid,
            MotionProfile profile,
            NavigationDigitalTwin twin,
            SessionObstacleOverlay overlay,
            NavigationInputAdapter input,
            NavigationCaptureAdapter frames,
            TwoStageMapLocalizer localizer,
            IUnstuckService unstuck,
            ICaptureHub capture,
            string captureConsumer,
            TimeProvider clock,
            Action<NavigationLiveSnapshot> publish,
            IFrameStabilityProbe? stabilityProbe = null,
            TimeSpan? cameraSettleDelay = null)
        {
            Grid = grid;
            _profile = profile;
            _twin = twin;
            Overlay = overlay;
            _input = input;
            _frames = frames;
            _localizer = localizer;
            _unstuck = unstuck;
            _capture = capture;
            _captureConsumer = captureConsumer;
            _clock = clock;
            _publish = publish;
            _promptDetector = new SpacePromptDetector();
            Func<TimeSpan, CancellationToken, Task> delay = (d, token) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, clock, token);

            _pitchLock = new PitchLock(input, frames, delayAsync: delay);
            _camera = new ReversibleCamera(input, twin, settleDelay: cameraSettleDelay, delayAsync: delay, stabilityProbe: stabilityProbe);
            _groundMotion = new GroundMotion(input, twin, frames, delayAsync: delay);
            var stepExecutor = new StepSequenceExecutor(input, frames, _promptDetector, twin, delayAsync: delay);
            var planner = new RoutePreRehearsalPlanner(profile);
            var anchorPolicy = new AnchorPolicy(grid.Metadata.SupportsMapUI, profile.AnchorMeters);

            _executor = new RouteExecutor(
                grid,
                planner,
                overlay,
                twin,
                _groundMotion,
                _camera,
                anchorPolicy,
                stepExecutor,
                localizer,
                new RecoveryPolicy(),
                unstuck,
                onProgress: OnRouteProgress,
                relockPitchAsync: async token => (await LockPitchAsync(token).ConfigureAwait(false)).Verified);
        }

        private async Task<T> RunInputPhaseAsync<T>(Func<Task<T>> phase)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            try { return await phase().ConfigureAwait(false); }
            finally { await _input.ReleaseAsync().ConfigureAwait(false); }
        }

        public async Task<PitchLockResult> LockPitchAsync(CancellationToken ct)
        {
            EmitSnapshot(NavigationLiveState.LockingPitch, "UI.Overlay.Nav.State.LockingPitch");
            var result = await RunInputPhaseAsync(() => _pitchLock.LockAsync(ct)).ConfigureAwait(false);
            if (result.Verified)
                _twin.SetPitchLocked(true);
            return result;
        }

        public async Task<PositionFix> LocalizeAsync(FixReason reason, GridPoint? prior, CancellationToken ct)
        {
            EmitSnapshot(NavigationLiveState.Localizing, "UI.Overlay.Nav.State.Localizing");
            var before = _twin.Current;
            GridPoint? predicted = before.PositionValid && double.IsFinite(before.State.Col) && double.IsFinite(before.State.Row)
                ? new GridPoint(before.State.Col, before.State.Row)
                : prior;
            var fix = await RunInputPhaseAsync(() => _localizer.LocateAsync(Grid, reason, prior, ct)).ConfigureAwait(false);
            var cur = _twin.Current;
            if (fix.CapturedMs > cur.MonoMs)
            {
                _twin.Apply(new MotionEvent(cur.Seq + 1, fix.CapturedMs, MotionEventKind.Tick, KeyMask.None, 0, 0, 0, InWorld: true)
                {
                    Mode = InputMode.World
                });
            }
            var snapped = PositionFixSupport.SnapToSupportedCell(Grid, fix, cur.PositionValid ? cur.State.Layer : null);
            if (!cur.BodyKnown && !snapped.BodyYawDeg.HasValue)
                snapped = snapped with { BodyYawDeg = 0 };
            _twin.Correct(snapped);
            RecordFix(predicted, snapped, reason);
            EmitSnapshot(NavigationLiveState.Localizing, "UI.Overlay.Nav.State.Localizing");
            return snapped;
        }

        public Task<RouteExecutionResult> NavigateToAsync(NavGoal goal, RoutePolicy? policy = null,
            Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default) =>
            NavigateRouteAsync([goal], policy, onArrival, ct);

        public async Task<RouteExecutionResult> NavigateRouteAsync(ImmutableArray<NavGoal> goals, RoutePolicy? policy = null,
            Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default)
        {
            EmitSnapshot(NavigationLiveState.Planning, "UI.Overlay.Nav.State.Planning");
            var snap = Overlay.Snapshot(Environment.TickCount64);
            var start = _twin.Current with { OverlayVersion = snap.Version };
            var request = new RouteRequest(start, goals, policy ?? RoutePolicy.Default, _profile.Id);
            var result = await RunInputPhaseAsync(() => _executor.ExecuteAsync(request, onArrival, ct)).ConfigureAwait(false);
            if (result.Succeeded)
                EmitSnapshot(NavigationLiveState.AtGoal, "UI.Overlay.Nav.State.AtGoal");
            else
                EmitSnapshot(NavigationLiveState.Travelling, "UI.Overlay.Nav.State.Travelling", result.FailureCode);
            return result;
        }

        public async Task<bool> AlignHeadingAsync(double targetYawDeg, CancellationToken ct)
        {
            var cur = _twin.Current;
            double sector = NavMath.Wrap360(targetYawDeg - cur.State.CameraYawDeg) / 45.0;
            KeyMask keys = ((int)Math.Round(sector) % 8) switch
            {
                0 => KeyMask.W,
                1 => KeyMask.W | KeyMask.D,
                2 => KeyMask.D,
                3 => KeyMask.S | KeyMask.D,
                4 => KeyMask.S,
                5 => KeyMask.S | KeyMask.A,
                6 => KeyMask.A,
                _ => KeyMask.W | KeyMask.A
            };
            return await RunInputPhaseAsync(() => _groundMotion.ExecuteTurnPulseIfNeededAsync(keys, _profile.PulseMs, ct))
                .ConfigureAwait(false);
        }

        public Task<CameraReceipt> TurnCameraAsync(double deltaDeg, CancellationToken ct) =>
            RunInputPhaseAsync(() => _camera.TurnAsync(deltaDeg, ct));

        public Task<CameraReceipt> RestoreCameraAsync(CameraReceipt receipt, CancellationToken ct) =>
            RunInputPhaseAsync(() => _camera.RestoreAsync(receipt, ct));

        public async Task RestoreAllCameraAsync(CancellationToken ct)
        {
            try { await _camera.RestoreAllAsync(ct).ConfigureAwait(false); }
            finally { await _input.ReleaseAsync().ConfigureAwait(false); }
        }

        public async Task WithContinuousViewAsync(Func<Func<double, CancellationToken, Task>, CancellationToken, Task> body, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(body);
            try
            {
                await body(async (targetYawDeg, token) =>
                {
                    double delta = NavMath.Wrap180(targetYawDeg - _twin.Current.State.CameraYawDeg);
                    if (Math.Abs(delta) <= MotionProfile.TurnToleranceDeg) return;
                    try { await _camera.TurnContinuousAsync(delta, token).ConfigureAwait(false); }
                    finally { await _input.ReleaseAsync().ConfigureAwait(false); }
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                double back = NavMath.Wrap180(-_twin.Current.State.CameraOffsetFromNorthDeg);
                if (!ct.IsCancellationRequested && _camera.PendingDepth == 0 && Math.Abs(back) > MotionProfile.TurnToleranceDeg)
                {
                    try { await _camera.TurnContinuousAsync(back, ct).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { Trace.TraceWarning("ContinuousViewRestoreFailed Error={0}", ex.Message); }
                    finally { await _input.ReleaseAsync().ConfigureAwait(false); }
                }
            }
        }

        public void RecordWaterline(double shoreNormalDeg)
        {
            var cur = _twin.Current;
            if (!cur.PositionValid || cur.Phase != MotionPhase.Idle || cur.State.ActiveKeys != KeyMask.None)
                return;
            _twin.Apply(new MotionEvent(cur.Seq + 1, Math.Max(cur.MonoMs, Environment.TickCount64),
                MotionEventKind.Waterline, KeyMask.None, 0, 0, 0, InWorld: true)
            {
                Mode = InputMode.World,
                ShoreNormalDeg = shoreNormalDeg
            });
        }

        public void SetTourOverlay(ImmutableArray<RadarTourNode> nodes, ImmutableArray<GridPoint> path, RadarTourSummary? summary)
        {
            _tourNodes = nodes;
            _tourPath = path;
            _tourSummary = summary;
            EmitSnapshot(NavigationLiveState.Travelling, "UI.Overlay.Nav.State.Travelling");
        }

        public IDisposable ConfigureMoveScan(Func<Mat, bool>? predicate, Func<TwinFrame, CancellationToken, Task>? onTargetInterrupt)
        {
            var prevPredicate = _groundMotion.MoveScanPredicate;
            var prevInterrupt = _executor.OnTargetInterrupt;
            _groundMotion.MoveScanPredicate = predicate;
            _executor.OnTargetInterrupt = onTargetInterrupt;
            return new ScopeRestore(() =>
            {
                _groundMotion.MoveScanPredicate = prevPredicate;
                _executor.OnTargetInterrupt = prevInterrupt;
            });
        }

        public IDisposable ConfigureTourWatchdog(double? replanDriftCells, Action? onMovement)
        {
            var prevDrift = _executor.ReplanDriftCells;
            var prevExecMove = _executor.OnMovement;
            var prevGroundMove = _groundMotion.OnMovement;
            _executor.ReplanDriftCells = replanDriftCells;
            _executor.OnMovement = onMovement;
            _groundMotion.OnMovement = onMovement;
            return new ScopeRestore(() =>
            {
                _executor.ReplanDriftCells = prevDrift;
                _executor.OnMovement = prevExecMove;
                _groundMotion.OnMovement = prevGroundMove;
            });
        }

        private sealed class ScopeRestore(Action restore) : IDisposable
        {
            private int _restored;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _restored, 1) == 0)
                    restore();
            }
        }

        public async Task NudgeAsync(KeyMask keys, int milliseconds, CancellationToken ct)
        {
            try
            {
                await _groundMotion.NudgeAsync(keys, milliseconds, ct).ConfigureAwait(false);
            }
            finally
            {
                await _input.ReleaseAsync().ConfigureAwait(false);
            }
        }

        public async Task BumpForwardWithoutTwinAsync(int milliseconds, CancellationToken ct)
        {
            int holdMs = Math.Clamp(milliseconds, 40, 400);
            try
            {
                await using (await _input.PressAsync(KeyMask.W, ct).ConfigureAwait(false))
                    await Task.Delay(TimeSpan.FromMilliseconds(holdMs), _clock, ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(60), _clock, ct).ConfigureAwait(false);
            }
            finally
            {
                await _input.ReleaseAsync().ConfigureAwait(false);
            }
        }

        public async Task<Mat?> CaptureWorldFrameAsync(CancellationToken ct)
        {
            using var captured = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            return captured is not null && !captured.Image.Empty() ? captured.Image.Clone() : null;
        }

        public async Task<RescueResult> RecoverAsync(RescueIntent intent, CancellationToken ct)
        {
            await _input.ReleaseAsync().ConfigureAwait(false);
            EmitSnapshot(NavigationLiveState.Recovering,
                intent == RescueIntent.NorthOnly ? "UI.Overlay.Nav.State.ResettingNorth" : "UI.Overlay.Nav.State.Recovering");
            return await _unstuck.UnstuckAsync(intent, ct).ConfigureAwait(false);
        }

        public void RequestPositionCheck() => _executor.RequestPositionCheck();

        internal void EmitSnapshot(NavigationLiveState state, string statusKey, string? detail = null)
        {
            var pose = _twin.Current;
            RecordTrailPoint(pose);
            var overlay = Overlay.Snapshot(Environment.TickCount64);
            _publish(new NavigationLiveSnapshot(
                state,
                Grid.Metadata.Key,
                Grid.Metadata.Spec,
                Grid.Metadata.Atlas,
                pose.Seq,
                pose,
                pose.State.Layer,
                _plannedPath,
                [.. _trail],
                [.. _fixes],
                overlay.Blocked,
                overlay.RiskSeconds,
                _stepCells,
                MapOpens,
                statusKey,
                detail)
            {
                RadarGrid = state is NavigationLiveState.Completed or NavigationLiveState.Failed ? null : Grid,
                TourNodes = _tourNodes,
                TourPath = _tourPath,
                TourSummary = _tourSummary
            });
        }

        private void OnRouteProgress(TwinFrame frame, RoutePlan? plan, PositionFix? lastFix, int mapOpens, string status)
        {
            if (plan is not null)
            {
                var pts = ImmutableArray.CreateBuilder<GridPoint>();
                if (!plan.Trajectory.IsDefaultOrEmpty)
                {
                    foreach (var tp in plan.Trajectory)
                        if (double.IsFinite(tp.Pose.Col) && double.IsFinite(tp.Pose.Row))
                            pts.Add(new GridPoint(tp.Pose.Col, tp.Pose.Row));
                }
                _plannedPath = pts.ToImmutable();

                var steps = ImmutableArray.CreateBuilder<CellId>();
                foreach (var seg in plan.Segments)
                {
                    if (seg.Kind is not (SegmentKind.SingleStep or SegmentKind.DoubleStep)) continue;
                    foreach (var edge in seg.Edges)
                        steps.Add(edge.To);
                }
                _stepCells = steps.ToImmutable();
            }

            if (lastFix is { } fix && fix.CapturedMs != _lastFixSeq)
            {
                var prev = _trail.Count > 0 ? _trail[^1] : (GridPoint?)null;
                RecordFix(prev, fix, FixReason.LongDistance);
            }

            var liveState = status == "AtGoal" ? NavigationLiveState.AtGoal
                : status == "Planned" ? NavigationLiveState.Planning
                : NavigationLiveState.Travelling;
            string key = liveState switch
            {
                NavigationLiveState.AtGoal => "UI.Overlay.Nav.State.AtGoal",
                NavigationLiveState.Planning => "UI.Overlay.Nav.State.Planning",
                _ => "UI.Overlay.Nav.State.Travelling"
            };
            EmitSnapshot(liveState, key, status is "Planned" or "AtGoal" ? null : status);
        }

        private void RecordTrailPoint(TwinFrame pose)
        {
            if (!pose.PositionValid || !double.IsFinite(pose.State.Col) || !double.IsFinite(pose.State.Row))
                return;
            var pt = new GridPoint(pose.State.Col, pose.State.Row);
            if (_trail.Count > 0 && NavMath.Distance(_trail[^1].Col - pt.Col, _trail[^1].Row - pt.Row) < 0.15)
                return;
            _trail.Add(pt);
            if (_trail.Count > 600)
                _trail.RemoveRange(0, _trail.Count - 600);
        }

        private void RecordFix(GridPoint? predicted, PositionFix fix, FixReason reason)
        {
            _lastFixSeq = fix.CapturedMs;
            double err = predicted is { } p ? NavMath.Distance(p.Col - fix.Point.Col, p.Row - fix.Point.Row) : 0;
            _fixes.Add(new ObservedFixMarker(_twin.Current.Seq, predicted, fix.Point, fix.Layer ?? _twin.Current.State.Layer, err, reason));
            if (_fixes.Count > 40)
                _fixes.RemoveAt(0);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                await _input.DisposeAsync().ConfigureAwait(false);
                EmitSnapshot(NavigationLiveState.Completed, "UI.Overlay.Nav.State.Completed");
            }
            finally
            {
                _localizer.Dispose();
                _promptDetector.Dispose();
                try { await _capture.ReleaseSessionAsync(_captureConsumer).ConfigureAwait(false); }
                catch (Exception ex) { Trace.TraceWarning("NavigationCaptureReleaseFailed Error={0}", ex.Message); }
            }
        }
    }
}
