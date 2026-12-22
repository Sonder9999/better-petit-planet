using System.Collections.Immutable;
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
    public async Task<INavigationSession> CreateSessionAsync(NavigationSessionOptions? options = null, CancellationToken ct = default)
    {
        var opts = options ?? new NavigationSessionOptions();
        var grid = await mapSource.LoadAsync(opts.AtlasDirectory, ct).ConfigureAwait(false);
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
            hudCheck: frame => SceneStateDetector.HasWorldHUD(frame, thresholds) && !zoomReader.IsMapOpen(frame),
            options: new TwoStageMapLocalizerOptions
            {
                ExpectedPlayerName = cfg.Navigation.ExpectedPlayerName,
                ToggleLoadGridForCalibration = cfg.Navigation.ToggleLoadGridForCalibration
            },
            delayAsync: (d, token) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, clock, token));

        var overlay = new SessionObstacleOverlay(grid, persistencePath: opts.ObstaclePersistencePath);
        long nowMs = Environment.TickCount64;
        var initialState = new TwinState(double.NaN, double.NaN, 0, double.NaN, 0, 0, 0, KeyMask.None, 0, 0);
        var initialFrame = new TwinFrame(0, nowMs, initialState, MotionPhase.Idle,
            PositionValid: false, BodyKnown: false, NorthTrusted: true, PitchLocked: false, OverlayVersion: overlay.Snapshot(nowMs).Version);
        var twin = new NavigationDigitalTwin(grid, profile, initialFrame);
        string captureConsumer = $"navigation.{Guid.NewGuid():N}";
        capture.AcquireSession(captureConsumer);
        var session = new NavigationSession(grid, profile, twin, overlay, navInput, navFrames, localizer, unstuck, capture, captureConsumer, clock);

        try
        {
            if (opts.LockPitchOnStart)
                await session.LockPitchAsync(ct).ConfigureAwait(false);
            if (opts.LocalizeOnStart && grid.Metadata.SupportsMapUI)
                await session.LocalizeAsync(FixReason.Start, null, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<PositionFix> LocalizeAsync(FixReason reason = FixReason.Start, GridPoint? prior = null, CancellationToken ct = default)
    {
        await using var session = await CreateSessionAsync(new NavigationSessionOptions
        {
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
        private readonly TwoStageMapLocalizer _localizer;
        private readonly SpacePromptDetector _promptDetector;
        private readonly PitchLock _pitchLock;
        private readonly ReversibleCamera _camera;
        private readonly GroundMotion _groundMotion;
        private readonly RouteExecutor _executor;
        private readonly IUnstuckService _unstuck;
        private readonly ICaptureHub _capture;
        private readonly string _captureConsumer;
        private int _disposed;

        public INavGridProvider Grid { get; }
        public INavigationDigitalTwin Twin => _twin;
        public IObstacleOverlay Overlay { get; }
        public int MapOpens => _executor.MapOpens + _localizer.MapOpenCount;
        public bool PitchLocked => _twin.Current.PitchLocked;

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
            TimeProvider clock)
        {
            Grid = grid;
            _profile = profile;
            _twin = twin;
            Overlay = overlay;
            _input = input;
            _localizer = localizer;
            _unstuck = unstuck;
            _capture = capture;
            _captureConsumer = captureConsumer;
            _promptDetector = new SpacePromptDetector();
            Func<TimeSpan, CancellationToken, Task> delay = (d, token) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, clock, token);

            _pitchLock = new PitchLock(input, frames, delayAsync: delay);
            _camera = new ReversibleCamera(input, twin, delayAsync: delay);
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
                relockPitchAsync: async token => (await LockPitchAsync(token).ConfigureAwait(false)).Verified);
        }

        public async Task<PitchLockResult> LockPitchAsync(CancellationToken ct)
        {
            var result = await _pitchLock.LockAsync(ct).ConfigureAwait(false);
            if (result.Verified)
                _twin.SetPitchLocked(true);
            return result;
        }

        public async Task<PositionFix> LocalizeAsync(FixReason reason, GridPoint? prior, CancellationToken ct)
        {
            var fix = await _localizer.LocateAsync(Grid, reason, prior, ct).ConfigureAwait(false);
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
            return snapped;
        }

        public Task<RouteExecutionResult> NavigateToAsync(NavGoal goal, RoutePolicy? policy = null,
            Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default) =>
            NavigateRouteAsync([goal], policy, onArrival, ct);

        public async Task<RouteExecutionResult> NavigateRouteAsync(ImmutableArray<NavGoal> goals, RoutePolicy? policy = null,
            Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default)
        {
            var snap = Overlay.Snapshot(Environment.TickCount64);
            var start = _twin.Current with { OverlayVersion = snap.Version };
            var request = new RouteRequest(start, goals, policy ?? RoutePolicy.Default, _profile.Id);
            try
            {
                return await _executor.ExecuteAsync(request, onArrival, ct).ConfigureAwait(false);
            }
            finally
            {
                await _input.ReleaseAsync().ConfigureAwait(false);
            }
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
            try
            {
                return await _groundMotion.ExecuteTurnPulseIfNeededAsync(keys, _profile.PulseMs, ct).ConfigureAwait(false);
            }
            finally
            {
                await _input.ReleaseAsync().ConfigureAwait(false);
            }
        }

        public Task<CameraReceipt> TurnCameraAsync(double deltaDeg, CancellationToken ct) =>
            _camera.TurnAsync(deltaDeg, ct);

        public Task<CameraReceipt> RestoreCameraAsync(CameraReceipt receipt, CancellationToken ct) =>
            _camera.RestoreAsync(receipt, ct);

        public Task RestoreAllCameraAsync(CancellationToken ct) =>
            _camera.RestoreAllAsync(ct);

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

        public Task<RescueResult> RecoverAsync(RescueIntent intent, CancellationToken ct) =>
            _unstuck.UnstuckAsync(intent, ct);

        public void RequestPositionCheck() => _executor.RequestPositionCheck();

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                await _input.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _localizer.Dispose();
                _promptDetector.Dispose();
                try { await _capture.ReleaseSessionAsync(_captureConsumer).ConfigureAwait(false); }
                catch { }
            }
        }
    }
}
