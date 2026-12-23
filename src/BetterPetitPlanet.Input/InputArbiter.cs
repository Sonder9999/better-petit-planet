using System.Diagnostics;
using System.Drawing;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Input;

public sealed partial class InputArbiter : IInputArbiter, IInputActivityMonitor
{
    public const int MaxRelativeMouseDelta = 256;

    private const int AdmissionFrozen = 1;
    private const int EmergencyRequested = 2;
    private const int LeftButton = -1;
    private const int RightButton = -2;
    private const int PostLeftButton = -3;
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMilliseconds(20);
    internal static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly GameKeyBindings DefaultGameKeys = new();
    private readonly object _gate = new();
    private readonly object _shutdownGate = new();
    private readonly IGameWindowMonitor _windowMonitor;
    private readonly IInputTransport _transport;
    private readonly TimeProvider _clock;
    private readonly IConfigService? _configService;
    private readonly ITimer _maintenance;
    private readonly WindowsInputMonitor? _inputMonitor;
    private readonly PhysicalInputActivity? _activity;
    private readonly Dictionary<int, HeldInput> _held = [];
    private LeaseState? _active;
    private bool _cursorClipped;
    private int _flags;
    private bool _disposed;

    public InputArbiter(IGameWindowMonitor windowMonitor)
        : this(windowMonitor, new WindowsInputTransport(), TimeProvider.System, monitorEmergencyKey: true) { }

    public InputArbiter(IGameWindowMonitor windowMonitor, IConfigService configService, TimeProvider? clock = null,
        HotkeyRegistry? hotkeys = null)
        : this(windowMonitor, new WindowsInputTransport(), clock ?? TimeProvider.System, monitorEmergencyKey: true,
            configService ?? throw new ArgumentNullException(nameof(configService)), hotkeys) { }

    internal InputArbiter(IGameWindowMonitor windowMonitor, IInputTransport transport, TimeProvider clock,
        bool monitorEmergencyKey = false, IConfigService? configService = null, HotkeyRegistry? hotkeys = null)
    {
        _windowMonitor = windowMonitor ?? throw new ArgumentNullException(nameof(windowMonitor));
        _transport = transport;
        _clock = clock;
        _configService = configService;
        _maintenance = clock.CreateTimer(OnMaintenance, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            if (monitorEmergencyKey)
            {
                _activity = new PhysicalInputActivity(clock, WindowIdentity.GetForegroundRoot, () => GameKeys,
                    WindowsInputMonitor.GetWindowAtPoint);
                _inputMonitor = new WindowsInputMonitor(_activity, RequestEmergencyStop, OnMonitorFailure,
                    hotkeys is null ? null : hotkeys.ObservePhysicalKey);
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            }
        }
        catch
        {
            _maintenance.Dispose();
            throw;
        }
    }

    public bool IsAdmissionFrozen => (Volatile.Read(ref _flags) & AdmissionFrozen) != 0;
    public int PendingReleaseCount
    {
        get
        {
            lock (_gate)
            {
                return _active is null || IsAdmissionFrozen ? _held.Count : 0;
            }
        }
    }
    public event EventHandler? EmergencyStopTriggered;
    public event EventHandler<InputReleaseFailure>? ShutdownReleaseFailed;

    private GameKeyBindings GameKeys => _configService?.Config.GameKeys ?? DefaultGameKeys;

    public PhysicalInputSnapshot Read(in GameWindowSnapshot window)
    {
        if (_activity is null || !window.AcceptsInput)
        {
            return default;
        }

        var current = ReadWindow();
        return current.AcceptsInput && current.HasSameClientGeometry(window) ? _activity.Read(current) : default;
    }

    public ulong ReadHeldKeys(in GameWindowSnapshot window, ReadOnlySpan<ushort> virtualKeys)
    {
        if (_activity is null || !window.AcceptsInput)
            return 0;

        var current = ReadWindow();
        return current.AcceptsInput && current.HasSameClientGeometry(window)
            ? _activity.ReadHeldKeys(current, virtualKeys) : 0;
    }

    public InputLease? TryAcquire(string ownerId, InputPriority priority, TimeSpan ttl) =>
        Acquire(ownerId, priority, ttl, null, allowBackground: false);

    public InputLease? TryAcquire(string ownerId, InputPriority priority, TimeSpan ttl, in GameWindowSnapshot expected) =>
        Acquire(ownerId, priority, ttl, expected, allowBackground: false);

    public InputLease? TryAcquireBackground(string ownerId, InputPriority priority, TimeSpan ttl, in GameWindowSnapshot expected) =>
        Acquire(ownerId, priority, ttl, expected, allowBackground: true);

    private InputLease? Acquire(string ownerId, InputPriority priority, TimeSpan ttl, GameWindowSnapshot? expected, bool allowBackground)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        if (!Enum.IsDefined(priority))
        {
            throw new ArgumentOutOfRangeException(nameof(priority));
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);

        lock (_gate)
        {
            if (IsAdmissionFrozen)
            {
                return null;
            }

            var window = ReadWindow();
            ValidateActiveLease(window);
            bool windowReady = allowBackground ? window.CanCapture : window.AcceptsInput;
            if (!windowReady || (expected is { } geometry &&
                (!geometry.CanCapture || !window.HasSameClientGeometry(geometry))) ||
                (_active is { } active && priority <= active.Lease.Priority))
            {
                return null;
            }

            if (!RevokeLease() || IsAdmissionFrozen)
            {
                return null;
            }

            var lease = new InputLease(ownerId, priority, Release);
            _active = new LeaseState(lease, window, expected.HasValue, allowBackground, _clock.GetTimestamp(), ttl);
            _maintenance.Change(MaintenanceInterval, MaintenanceInterval);
            return lease;
        }
    }

    public bool TryRenew(InputLease lease, TimeSpan ttl)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        lock (_gate)
        {
            if (!TryGetLeaseWindow(lease, allowBackground: _active?.AllowBackground == true, out _, out long now))
            {
                return false;
            }

            _active = _active! with { Started = now, TTL = ttl };
            return true;
        }
    }

    private bool TryGetInputWindow(InputLease lease, out GameWindowSnapshot window, out long now) =>
        TryGetLeaseWindow(lease, allowBackground: false, out window, out now);

    private bool TryGetBackgroundWindow(InputLease lease, out GameWindowSnapshot window, out long now) =>
        TryGetLeaseWindow(lease, allowBackground: true, out window, out now);

    private bool TryGetLeaseWindow(InputLease lease, bool allowBackground, out GameWindowSnapshot window, out long now)
    {
        window = default;
        now = default;
        if (IsAdmissionFrozen || !ReferenceEquals(_active?.Lease, lease))
        {
            return false;
        }

        window = ReadWindow();
        now = _clock.GetTimestamp();
        ValidateActiveLease(window, now);
        if (_active is null || IsAdmissionFrozen)
        {
            return false;
        }

        return allowBackground ? window.CanCapture : window.AcceptsInput;
    }

    private GameWindowSnapshot ReadWindow()
    {
        try
        {
            return _windowMonitor.GetSnapshot();
        }
        catch (Exception ex)
        {
            Trace.TraceError("Input window check failed: {0}", ex);
            return default;
        }
    }

    private void ValidateActiveLease(GameWindowSnapshot window, long? now = null)
    {
        if (_active is { } active && (!(active.AllowBackground ? window.CanCapture : window.AcceptsInput) ||
            window.Handle != active.Window.Handle ||
            window.ProcessId != active.Window.ProcessId ||
            (active.GeometryBound && !window.HasSameClientGeometry(active.Window)) ||
            _clock.GetElapsedTime(active.Started, now ?? _clock.GetTimestamp()) >= active.TTL))
        {
            RevokeLease();
        }
    }

    internal void Release(InputLease lease)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_active?.Lease, lease))
            {
                RevokeLease();
            }
        }
    }

    public bool ReleaseAll()
    {
        lock (_gate)
        {
            return RevokeLease();
        }
    }

    private bool RevokeLease()
    {
        _active = null;
        if (_cursorClipped)
        {
            _cursorClipped = false;
            try { _transport.SetCursorClip(null); }
            catch (Exception ex) { Trace.TraceError("Cursor confinement release failed: {0}", ex); }
        }
        // Owned releases must continue across focus loss, a target change, or frozen admission.
        foreach (var (control, held) in _held.ToArray())
        {
            SendRelease(control, held);
        }

        if (_held.Count != 0)
        {
            return false;
        }
        if (!_disposed)
        {
            _maintenance.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        Monitor.PulseAll(_gate);
        return true;
    }

    private bool SendRelease(int control, HeldInput held)
    {
        try
        {
            bool released = held.PostTarget is { } post
                ? _transport.PostLeftButton(post.Window, post.ClientX, post.ClientY, isDown: false)
                : _transport.Send([new(held.Button, false)]) == 1;
            if (released)
            {
                _held.Remove(control);
                return true;
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError("Owned input release failed: {0}", ex);
        }
        return false;
    }

    private void OnMaintenance(object? _)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                if (_active is null || IsAdmissionFrozen)
                {
                    RevokeLease();
                }
                else
                {
                    ValidateActiveLease(ReadWindow());
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError("Input maintenance failed: {0}", ex);
            OnMonitorFailure();
        }
    }

    public void FreezeAdmission()
    {
        Interlocked.Or(ref _flags, AdmissionFrozen);
        ReleaseAll();
    }

    internal void RequestEmergencyStop()
    {
        // Hook callbacks cannot wait for an arbiter lock while another thread calls SendInput.
        int previous = Interlocked.Or(ref _flags, AdmissionFrozen | EmergencyRequested);
        if ((previous & EmergencyRequested) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static arbiter => arbiter.CompleteEmergencyStop(), this, preferLocal: false);
        }
    }

    private void CompleteEmergencyStop()
    {
        ReleaseAll();
        foreach (EventHandler handler in EmergencyStopTriggered?.GetInvocationList() ?? [])
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Trace.TraceError("Emergency stop subscriber failed: {0}", ex);
            }
        }
    }

    private void OnMonitorFailure()
    {
        int previous = Interlocked.Or(ref _flags, AdmissionFrozen);
        if ((previous & AdmissionFrozen) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static arbiter => arbiter.ReleaseAll(), this, preferLocal: false);
        }
    }

    private void OnProcessExit(object? sender, EventArgs args) => Dispose();

    private int DrainShutdown()
    {
        // Shutdown is time-bounded even if the injected lease clock has stopped advancing.
        long started = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            while (!RevokeLease())
            {
                TimeSpan remaining = ShutdownDrainTimeout - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                // Allow timer and emergency cleanup to run between attempts. Also retry here on process exit.
                Monitor.Wait(_gate, remaining < MaintenanceInterval ? remaining : MaintenanceInterval);
            }

            _disposed = true;
            _maintenance.Dispose();
            return _held.Count;
        }
    }

    public void Dispose()
    {
        Interlocked.Or(ref _flags, AdmissionFrozen);
        int pending;
        lock (_shutdownGate)
        {
            if (_disposed)
            {
                return;
            }
            pending = DrainShutdown();
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            _inputMonitor?.Dispose();
        }

        if (pending != 0)
        {
            Trace.TraceError("Windows did not accept {0} owned input releases before the shutdown deadline.", pending);
            foreach (EventHandler<InputReleaseFailure> handler in ShutdownReleaseFailed?.GetInvocationList() ?? [])
            {
                try
                {
                    handler(this, new InputReleaseFailure(pending));
                }
                catch (Exception ex)
                {
                    Trace.TraceError("Shutdown release subscriber failed: {0}", ex);
                }
            }
        }
    }

    private sealed record LeaseState(InputLease Lease, GameWindowSnapshot Window, bool GeometryBound, bool AllowBackground, long Started, TimeSpan TTL);
    private readonly record struct PostMouseTarget(nint Window, int ClientX, int ClientY);
    private readonly record struct HeldInput(InputButton Button, GameAction? Action, PostMouseTarget? PostTarget = null);
}
