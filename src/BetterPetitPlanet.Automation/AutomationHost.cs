using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed partial class AutomationHost : IAutomationHost
{
    private const string CaptureConsumer = "automation.host";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan LeaseTTL = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ShutdownCleanupDeadline = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly Dictionary<string, ModuleRegistration> _modules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModuleRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _retiring = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModuleStatus> _notifications = new(StringComparer.Ordinal);
    private readonly ICaptureHub _capture;
    private readonly IPerceptionBus _perception;
    private readonly IGameWindowMonitor _windows;
    private readonly IInputArbiter _input;
    private readonly IConfigService _config;
    private readonly ISceneGuard _scene;
    private readonly IStaminaGuardService _stamina;
    private readonly IToolWheelService _toolWheel;
    private readonly IDialogSkipGuard _dialog;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly bool _autoTick;
    private bool _session;
    private bool _notifying;
    private int _ticking;
    private bool _stopping;
    private bool _emergency;
    private Task? _shutdown;
    private Task _captureRelease = Task.CompletedTask;

    private FrameRead? _safetyRead;
    private PerceptionSnapshot? _latestSafety;
    private readonly PerceptionRead _commandRead = new();
    private readonly PerceptionRead _staminaRead = new();
    private readonly PerceptionRead _modalRead = new();
    private ModalOperation? _modal;
    private StaminaGuardStatus _staminaStatus;
    private long _afterFrame;
    private long _safetyEpoch;
    private long? _evaluatedGeneration;
    private GuardStopReason _environmentReason;

    public AutomationHost(IEnumerable<IAutomationModule> modules, ICaptureHub capture, IPerceptionBus perception,
        IGameWindowMonitor windows, IInputArbiter input, IConfigService config, ISceneGuard scene,
        IStaminaGuardService stamina, IToolWheelService toolWheel, IDialogSkipGuard dialog, TimeProvider clock)
        : this(modules, capture, perception, windows, input, config, scene, stamina, toolWheel, dialog, clock, autoTick: true) { }

    internal AutomationHost(IEnumerable<IAutomationModule> modules, ICaptureHub capture, IPerceptionBus perception,
        IGameWindowMonitor windows, IInputArbiter input, IConfigService config, ISceneGuard scene,
        IStaminaGuardService stamina, IToolWheelService toolWheel, IDialogSkipGuard dialog, TimeProvider clock, bool autoTick)
    {
        foreach (var module in modules)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(module.ModuleId);
            ArgumentException.ThrowIfNullOrWhiteSpace(module.LocalizationKey);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(module.DefaultCadenceMs);
            if (module.InputPriority is not (InputPriority.Background or InputPriority.NormalAction or InputPriority.CriticalAction))
                throw new ArgumentException("AutomationModuleInputPriority", nameof(modules));
            _modules.Add(module.ModuleId, new ModuleRegistration(module));
        }

        _capture = capture;
        _perception = perception;
        _windows = windows;
        _input = input;
        _config = config;
        _scene = scene;
        _stamina = stamina;
        _toolWheel = toolWheel;
        _dialog = dialog;
        _clock = clock;
        _autoTick = autoTick;
        _timer = clock.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _input.EmergencyStopTriggered += OnEmergencyStop;
    }

    public event EventHandler<ModuleStatus>? StatusChanged;
    public int PendingInputReleases => _input.PendingReleaseCount;
    public PerceptionSnapshot? LatestPerception => Volatile.Read(ref _latestSafety);

    public ImmutableArray<ModuleStatus> GetStatuses()
    {
        lock (_gate)
            return _modules.Values.Select(registration => registration.Status).ToImmutableArray();
    }

    public bool StartModule(string moduleId)
    {
        lock (_gate)
        {
            if (_stopping || _input.IsAdmissionFrozen || !_modules.TryGetValue(moduleId, out var registration) ||
                _runs.ContainsKey(moduleId) || _retiring.TryGetValue(moduleId, out var pending) && !pending.IsCompleted)
                return false;

            _retiring.Remove(moduleId);
            registration.Telemetry = null;
            var run = new ModuleRun(registration);
            if (run.NeedsFrame && !_session)
            {
                _capture.AcquireSession(CaptureConsumer);
                _session = true;
            }
            bool startTimer = _runs.Count == 0 && _autoTick;
            _runs.Add(moduleId, run);
            if (run.Module.SupportsStaminaGuard)
                _stamina.OnModuleStarted();
            Publish(registration, run.Id.RunId, run.NeedsFrame ? ModuleStatusCode.WaitingForCapture : ModuleStatusCode.Running);
            if (startTimer)
                _timer.Change(TimeSpan.Zero, PollInterval);
            return true;
        }
    }

    public bool StopModule(string moduleId)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(moduleId, out var run))
                return false;
            EndRun(run, ModuleStatusCode.Stopped, GuardStopReason.Stopped);
            UpdateSession();
            return true;
        }
    }

    public void StopAll()
    {
        lock (_gate)
            EndAll(ModuleStatusCode.Stopped, GuardStopReason.Stopped);
    }

    public bool AcknowledgeStaminaRestocked()
    {
        lock (_gate)
        {
            if (_stopping || !_session || _input.IsAdmissionFrozen)
                return false;
            var context = Context(_staminaRead.Compatible(_latestSafety, _safetyEpoch), _windows.GetSnapshot(),
                _capture.CurrentGeneration, _clock.GetTimestamp());
            return _stamina.AcknowledgeRestocked(context);
        }
    }

    public ValueTask ShutdownAsync()
    {
        lock (_gate)
        {
            if (_shutdown is null)
            {
                _stopping = true;
                _input.EmergencyStopTriggered -= OnEmergencyStop;
                _input.FreezeAdmission();
                EndAll(ModuleStatusCode.Shutdown, GuardStopReason.Stopped);
                DropFrameReads();
                bool releaseCapture = _session;
                _session = false;
                _shutdown = CompleteShutdownAsync(_timer.DisposeAsync(), _retiring.ToArray(), releaseCapture);
            }
            return new(_shutdown);
        }
    }

    public ValueTask DisposeAsync() => ShutdownAsync();

    private async Task CompleteShutdownAsync(ValueTask timerStopped, KeyValuePair<string, Task>[] retiring, bool releaseCapture)
    {
        using var deadline = new CancellationTokenSource(ShutdownCleanupDeadline);
        try
        {
            await timerStopped.AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(retiring.Select(run => run.Value)).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            lock (_gate)
            {
                foreach (var (id, task) in retiring)
                {
                    if (task.IsCompleted)
                        continue;
                    var registration = _modules[id];
                    Publish(registration, registration.Status.RunId, ModuleStatusCode.Shutdown, new(GuardStopReason.Timeout));
                    Trace.TraceWarning("AutomationShutdownCleanupTimedOut ModuleId={0}", id);
                }
            }
        }
        finally
        {
            var release = releaseCapture ? BeginCaptureRelease() : _captureRelease;
            try { await release.WaitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !release.IsCanceled)
            {
                Trace.TraceWarning("AutomationCaptureReleaseStillPending");
            }
        }
    }

    private void OnEmergencyStop(object? sender, EventArgs args)
    {
        lock (_gate)
        {
            if (!_stopping)
                EndForEmergency();
        }
    }

    private void EndForEmergency()
    {
        if (_emergency)
            return;
        _emergency = true;
        EndAll(ModuleStatusCode.EmergencyStopped, GuardStopReason.Emergency);
    }

    private void EndAll(ModuleStatusCode code, GuardStopReason reason)
    {
        foreach (var run in _runs.Values.ToArray())
            EndRun(run, code, reason);
        _stamina.Interrupt(reason);
        UpdateSession();
    }

    private void EndRun(ModuleRun run, ModuleStatusCode code, GuardStopReason reason, string? error = null)
    {
        _runs.Remove(run.Id.ModuleId);
        Release(run);
        if (_modal?.Owner == run)
            CancelModal(reason);
        var cancellation = run.Stop.CancelAsync();
        _retiring[run.Id.ModuleId] = Task.Run(() => FinishCancellationAsync(run, cancellation));
        if (!_runs.Values.Any(candidate => candidate.Module.SupportsStaminaGuard))
            _stamina.Interrupt(reason);
        if (code != ModuleStatusCode.Completed)
            run.Registration.Telemetry = null;
        Publish(run.Registration, run.Id.RunId, code, new(reason, ErrorType: error));
    }

    private static async Task FinishCancellationAsync(ModuleRun run, Task cancellation)
    {
        var stop = run.Stop;
        using (stop)
        {
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception error)
            {
                Trace.TraceWarning("AutomationCancellationCallbackFailed ErrorType={0}", error.GetType().Name);
            }
            if (run.Pending is { } pending)
            {
                try { await pending.ConfigureAwait(false); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Trace.TraceWarning("StoppedModuleTickFailed ErrorType={0}", error.GetType().Name);
                }
                catch (OperationCanceledException) { }
            }
            try { await run.Module.OnRunEndedAsync(run.Id).ConfigureAwait(false); }
            catch (Exception error)
            {
                Trace.TraceWarning("AutomationRunCleanupFailed ModuleId={0} ErrorType={1}", run.Id.ModuleId, error.GetType().Name);
            }
        }
    }

    private void UpdateSession()
    {
        if (_stopping)
            return;
        if (_session && !_runs.Values.Any(run => run.NeedsFrame))
        {
            _stamina.Interrupt(GuardStopReason.Stopped);
            DropFrameReads();
            _session = false;
            _captureRelease = BeginCaptureRelease();
        }
        if (_runs.Count == 0 && _autoTick)
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private Task BeginCaptureRelease()
    {
        var release = _capture.ReleaseSessionAsync(CaptureConsumer);
        if (!_captureRelease.IsCompleted)
            release = Task.WhenAll(_captureRelease, release);
        ObserveFault(release, "AutomationCaptureReleaseFailed");
        return release;
    }

    internal void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) != 0)
            return;
        try
        {
            lock (_gate)
            {
                if (_runs.Count == 0 || _stopping)
                    return;
                if (_input.IsAdmissionFrozen)
                {
                    EndForEmergency();
                    return;
                }

                try { TickCore(); }
                catch (Exception error)
                {
                    EndAll(ModuleStatusCode.Faulted, GuardStopReason.InvalidEvidence);
                    Trace.TraceWarning("AutomationHostTickFailed ErrorType={0}", error.GetType().Name);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private void Publish(ModuleRegistration module, Guid? run, ModuleStatusCode code, ModuleStatusParameters parameters = default)
    {
        var status = new ModuleStatus(module.Module.ModuleId, module.Module.LocalizationKey, run, code, parameters)
        {
            Telemetry = module.Telemetry
        };
        if (status == module.Status)
            return;
        module.Status = status;
        if (StatusChanged is null)
            return;
        _notifications[status.ModuleId] = status;
        if (!_notifying)
        {
            _notifying = true;
            ThreadPool.UnsafeQueueUserWorkItem(static host => host.DeliverStatuses(), this, preferLocal: false);
        }
    }

    private void DeliverStatuses()
    {
        while (true)
        {
            ModuleStatus[] statuses;
            lock (_gate)
            {
                if (_notifications.Count == 0)
                {
                    _notifying = false;
                    return;
                }
                statuses = _notifications.Values.ToArray();
                _notifications.Clear();
            }
            foreach (var status in statuses)
            foreach (EventHandler<ModuleStatus> handler in StatusChanged?.GetInvocationList() ?? [])
            {
                try { handler(this, status); }
                catch (Exception error)
                {
                    Trace.TraceWarning("AutomationStatusSubscriberFailed ErrorType={0}", error.GetType().Name);
                }
            }
        }
    }

    private sealed class ModuleRegistration(IAutomationModule module)
    {
        public IAutomationModule Module { get; } = module;
        public ModuleStatus Status { get; set; } = new(module.ModuleId, module.LocalizationKey, null, ModuleStatusCode.Stopped, default);
        public AutomationTelemetry? Telemetry { get; set; }
    }

    private sealed class ModuleRun(ModuleRegistration registration)
    {
        public ModuleRegistration Registration { get; } = registration;
        public IAutomationModule Module => Registration.Module;
        public AutomationRunId Id { get; } = new(registration.Module.ModuleId, Guid.NewGuid());
        public CancellationTokenSource Stop { get; } = new();
        public bool NeedsFrame => Module.RequiredCapabilities != AutomationCapabilities.None ||
            Module.RequiredPerception != PerceptionMask.None || Module.SupportsStaminaGuard || Module.SupportsPostCatchDismissal;
        public Task<ModuleDecision>? Pending;
        public long? StartedAt;
        public long? LastFrameTickAt;
        public int CadenceMs = registration.Module.DefaultCadenceMs;
        public long LastScheduledFrame;
        public long DeferredFrame;
        public PerceptionMask PendingDispatchPerception;
        public bool SafeToEat;
        public bool Incompatible;
        public long PhaseEpoch = -1;
        public long ObservedFrame;
        public long UnconfirmedPhaseFrame;
        public long? InputBaselineTimestamp;
        public InputLease? Lease;
        public (long CapturedAt, TimeSpan MaxAge)? LeaseEvidence;
        public (long Started, TimeSpan Duration, bool IsLeftButton)? Pulse;
        public long? PulseReleasedAt;
        public AutomationInputReceipt? InputReceipt;
        public GuardStopReason Interruption;
        public GuardStopReason LastSafetyReason;
        public ModuleStatusCode LastInput = ModuleStatusCode.Running;
        public GuardOperationStatus Operation;
    }

    private enum ModalKind { Wheel, Dialog }
    private sealed record ModalOperation(ModuleRun Owner, Guid RequestId, ModalKind Kind);
    private sealed record ModuleDecision(ModuleRun Run, AutomationTickResult Result, PerceptionSnapshot? Evidence, long Epoch);
    private sealed record FrameRead(CaptureFrameRef Frame, Task<PerceptionSnapshot> Task);
}
