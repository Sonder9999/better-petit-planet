using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public sealed class MapScannerModule(ICaptureHub capture, MapScannerPipeline pipeline, ISceneGuard scene,
    IPerceptionBus perception, TimeProvider clock, IInputActivityMonitor? activity = null,
    IGameWindowMonitor? windows = null) : IAutomationModule
{
    private static readonly TimeSpan StartupInputGrace = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan SceneLossGrace = TimeSpan.FromMilliseconds(600);
    private Scan? _scan;

    public string ModuleId => "map-scanner";
    public string LocalizationKey => "Module.MapScanner";
    public AutomationCapabilities RequiredCapabilities => AutomationCapabilities.Capture |
        AutomationCapabilities.Perception | AutomationCapabilities.Input;
    public bool SupportsStaminaGuard => false;
    public int DefaultCadenceMs => 10;
    public InputPriority InputPriority => InputPriority.NormalAction;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene;
    public bool ReceivesInterruptions => true;
    public bool TicksWithoutCapture => true;

    public GuardStopReason? CheckInputScene(PerceptionSnapshot snapshot) =>
        (_scan is null || _scan.Input.Opening) && SceneGuard.IsPlayable(snapshot)
            ? GuardStopReason.None : SceneGuard.CheckMapScene(snapshot);

    public GuardStopReason CheckCommand(AutomationCommand command, PerceptionSnapshot latest) =>
        command.Action == GameAction.ToggleMap
            ? SceneGuard.IsPlayable(latest) ? GuardStopReason.None : GuardStopReason.SceneBlocked
            : SceneGuard.CheckMapScene(latest);

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context)
    {
        bool mapOpen = context.Frame is { } frame && context.Perception is { Status: PerceptionFrameStatus.Valid } observation &&
            observation.Frame == frame.Info && scene.CheckMap(new(observation, context.Window, capture.CurrentGeneration,
                context.NowTimestamp, false, context.StopToken), SceneGuard.NormalMaxAge) == GuardStopReason.None;
        bool playable = SceneGuard.IsPlayable(context.Perception) && context.Frame?.Info == context.Perception?.Frame;
        if (_scan is null)
        {
            // Allow startup even if a click/focus transition just stamped ManualInput or StaleFrame;
            // wait only for the game window to be focused in world or map and no active emergency/stop.
            bool fatalPreStart = context.Interruption is GuardStopReason.Emergency or GuardStopReason.Stopped;
            if ((!mapOpen && !playable) || !context.Window.AcceptsInput || fatalPreStart)
                return ValueTask.FromResult(default(AutomationTickResult));
            context.StopToken.ThrowIfCancellationRequested();
            long now = context.NowTimestamp;
            var scan = new Scan(new MapScannerInput(clock, activity, windows), now, context.Frame!.Info.CapturedTimestamp);
            var adapter = new MapCaptureAdapter(capture, perception, context.Window, context.Frame.Info.Generation, clock);
            scan.Work = Task.Run(() => pipeline.RunLiveScanAsync(adapter, scan.Input, context.Window.ClientScreenRect.Size,
                scan.Publish, context.StopToken), context.StopToken);
            _scan = scan;
        }

        var active = _scan;
        if (active.Work.IsCompleted)
        {
            MapScanReport report;
            try
            {
                report = active.Work.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("MapScanWorkFailed Type={0} Message={1} Stage={2}",
                    ex.GetType().Name, ex.Message, active.Progress.Stage);
                throw;
            }
            return ValueTask.FromResult(new AutomationTickResult
            {
                Completed = true,
                Telemetry = active.Progress with { Stage = MapScannerStage.Completed, Report = report }
            });
        }
        var progress = active.Progress;
        bool capturing = progress.Stage < MapScannerStage.Stitching;
        if (capturing)
        {
            if (mapOpen || active.Input.Opening)
                active.SceneBlockedSince = null;

            var interruption = context.Interruption;
            if (interruption == GuardStopReason.LeaseLost &&
                context.InputReceipt is { Reason: GuardStopReason.LeaseLost, ReleasedAfterLeaseLoss: true } &&
                active.Input.AwaitingPointerRelease && context.Window.AcceptsInput)
            {
                // The host revoked an expired drag before the explicit up. Let Poll consume
                // the negative receipt. The next gesture still needs fresh map evidence and a new lease.
            }
            else if (interruption == GuardStopReason.StaleFrame)
            {
                // Static map views during settle delays legitimately go >100ms between WGC frames.
            }
            else if (interruption == GuardStopReason.ManualInput &&
                clock.GetElapsedTime(active.StartedAt, context.NowTimestamp) < StartupInputGrace)
            {
                // Ignore residual mouse release/drift from activating the game window on scan start.
                active.Baseline = context.NowTimestamp;
            }
            else if (interruption == GuardStopReason.SceneBlocked)
            {
                active.SceneBlockedSince ??= context.NowTimestamp;
                if (clock.GetElapsedTime(active.SceneBlockedSince.Value, context.NowTimestamp) >= SceneLossGrace)
                {
                    System.Diagnostics.Trace.TraceWarning("MapScanAborted Reason={0} Stage={1}", interruption, progress.Stage);
                    throw new InvalidOperationException("MapScan" + interruption);
                }
            }
            else if (interruption != GuardStopReason.None)
            {
                System.Diagnostics.Trace.TraceWarning("MapScanAborted Reason={0} Stage={1}", interruption, progress.Stage);
                throw new InvalidOperationException("MapScan" + interruption);
            }
        }
        var command = capturing ? active.Input.Poll(context, active.Input.TogglePending ? playable : mapOpen) : null;
        bool pastGrace = clock.GetElapsedTime(active.StartedAt, context.NowTimestamp) >= StartupInputGrace;
        return ValueTask.FromResult(new AutomationTickResult(command, IncompatibleWithGuards: capturing)
        {
            Telemetry = progress,
            InputBaselineTimestamp = capturing && pastGrace ? active.Baseline : null
        });
    }

    public async ValueTask OnRunEndedAsync(AutomationRunId run)
    {
        var scan = _scan;
        _scan = null;
        if (scan is null)
            return;
        try { await scan.Work.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("MapScanEnded ErrorType={0}", error.GetType().Name);
        }
    }

    private sealed class Scan(MapScannerInput input, long startedAt, long baseline)
    {
        private MapScannerTelemetry _progress = new(MapScannerStage.PreparingMap);

        public MapScannerInput Input { get; } = input;
        public long StartedAt { get; } = startedAt;
        public long Baseline { get; set; } = baseline;
        public long? SceneBlockedSince { get; set; }
        public Task<MapScanReport> Work { get; set; } = null!;
        public MapScannerTelemetry Progress => Volatile.Read(ref _progress);
        public void Publish(MapScannerTelemetry progress) => Volatile.Write(ref _progress, progress);
    }
}
