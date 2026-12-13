using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask.Music.Service;

public enum ObservationHealth { Stopped, Installing, Tracking, HookUnavailable, Faulted, Stopping, UnhookFailed, Disposed }
public sealed record ObservationHealthSnapshot(long ObservationEpoch, long Incarnation, ObservationHealth Health,
    string? LastFailure = null, bool NativeOperationInFlight = false, int ActiveCallbacks = 0,
    bool NotificationInFlight = false, bool DeadlineExceeded = false)
{
    public bool IsObserving => Health == ObservationHealth.Tracking;
}

public sealed class MusicInputObserver : IDisposable
{
    private sealed class Registration(long epoch, long incarnation)
    {
        public readonly long Epoch = epoch, Incarnation = incarnation;
        public IntPtr Handle;
        public int Revoked;
        public MusicKeyboardHookCallback Callback = null!;
    }
    private static long _nextEpoch;
    private readonly IMusicInputHookNative _native;
    private readonly PhysicalKeyboardState _physicalKeys = new();
    private readonly MusicPhysicalKeys _keys = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _tasks = new();
    private readonly List<Registration> _registrations = [];
    private ObservationHealthSnapshot _health = new(0, 0, ObservationHealth.Stopped);
    private Registration? _current;
    private SynchronizationContext? _hookContext;
    private Task<ObservationHealthSnapshot>? _recovery, _shutdown;
    private Task _postedOperation = Task.CompletedTask;
    private Task _releaseRecoveryTask = Task.CompletedTask;
    private long _incarnation, _wakeVersion, _physicalVersion;
    private int _closing, _disposed, _nativeInFlight, _callbacks, _wakePending;
    private Exception? _pendingFailure;
    private int _pendingStop, _pendingUnlock;
    internal event Action? EmergencyStop;
    internal event Action? ReleasePointer;
    public Func<bool>? CanObserve { get; set; }
    public event Action<string, string, double>? InputObserved;
    public event Action<Exception>? ObservationFailed;
    public event Action<ObservationHealthSnapshot>? HealthChanged;
    public string[] ActiveKeys => _keys.ActiveKeys;
    public bool IsTracking => HealthSnapshot.IsObserving;
    public ObservationHealthSnapshot HealthSnapshot => Volatile.Read(ref _health) with
    {
        NativeOperationInFlight = Volatile.Read(ref _nativeInFlight) != 0 || !Volatile.Read(ref _postedOperation).IsCompleted,
        ActiveCallbacks = Volatile.Read(ref _callbacks),
        NotificationInFlight = Volatile.Read(ref _wakePending) != 0
    };
    public Task Completion { get { lock (_tasks) return _shutdown is { } task ? task : Task.CompletedTask; } }
    public Task RecoveryCompletion => Volatile.Read(ref _releaseRecoveryTask);

    public MusicInputObserver() : this(new MusicInputHookNative()) { }
    public MusicInputObserver(IMusicInputHookNative native) => _native = native ?? throw new ArgumentNullException(nameof(native));
    public bool IsPhysicalKeyDown(string key) => IsPhysicalKeyDown(HardwareInputSimulator.GetVirtualKey(key));
    public bool IsPhysicalKeyDown(ushort virtualKey) => _physicalKeys.IsHeld(virtualKey);
    public bool IsPhysicalKeyDown(ushort scan, ushort vk) => _physicalKeys.IsHeld(scan, vk);
    public bool IsPhysicalKeyDown(ushort scan, ushort vk, bool extended) => _physicalKeys.IsHeld(scan, vk, extended);
    public PhysicalKeyObservation GetPhysicalObservation(ushort scan, ushort vk, bool extended = false) =>
        HealthSnapshot.IsObserving ? _physicalKeys.GetObservation(scan, vk, extended) : PhysicalKeyObservation.HookUnavailable;
    public bool ShouldDeferPhysicalRelease(ushort scan, ushort vk, bool extended) =>
        GetPhysicalObservation(scan, vk, extended) is PhysicalKeyObservation.HookUnavailable or PhysicalKeyObservation.Unknown or PhysicalKeyObservation.ObservedHeld;

    public InputPhysicalObservation GetInputObservation(ushort scan, ushort vk, bool extended, long expectedEpoch)
    {
        var before = Volatile.Read(ref _health);
        var registration = Volatile.Read(ref _current);
        if (!before.IsObserving || Volatile.Read(ref _closing) != 0 || registration == null ||
            Volatile.Read(ref registration.Revoked) != 0 || registration.Epoch != before.ObservationEpoch)
            return new(before.ObservationEpoch, false, InputPhysicalState.Unknown);
        var observation = _physicalKeys.GetObservation(scan, vk, extended, expectedEpoch);
        if (!ReferenceEquals(before, Volatile.Read(ref _health)) || Volatile.Read(ref registration.Revoked) != 0 ||
            _physicalKeys.ObservationEpoch != before.ObservationEpoch)
            return new(before.ObservationEpoch, false, InputPhysicalState.Unknown);
        return new(before.ObservationEpoch, true, observation switch
        {
            PhysicalKeyObservation.ObservedHeld => InputPhysicalState.Held,
            PhysicalKeyObservation.ObservedReleased => InputPhysicalState.Released,
            PhysicalKeyObservation.ObservingNoDownSeen => InputPhysicalState.NoDownSeen,
            _ => InputPhysicalState.Unknown
        });
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closing) != 0, this);
        if (IsTracking) return;
        if (!_lifecycle.Wait(0)) throw new InvalidOperationException("Observation lifecycle is already running.");
        try
        {
            // WH_KEYBOARD_LL is delivered on this thread. Recovery must return to its message pump.
            _hookContext ??= SynchronizationContext.Current;
            if (_native is MusicInputHookNative && _hookContext == null)
            {
                var error = new InvalidOperationException("A message-pumping synchronization context is required for the keyboard hook.");
                Publish(Volatile.Read(ref _health) with { Health = ObservationHealth.HookUnavailable, LastFailure = Describe(error) });
                throw error;
            }
            if (_registrations.Count != 0) throw new InvalidOperationException("Use RecoverAsync after an observation failure.");
            InstallRegistration();
        }
        finally { _lifecycle.Release(); }
    }

    private void InstallRegistration(long deadlineMs = long.MaxValue)
    {
        if (Volatile.Read(ref _closing) != 0) return;
        if (Environment.TickCount64 >= deadlineMs) throw new TimeoutException("Observation deadline exceeded before installation.");
        var registration = new Registration(Interlocked.Increment(ref _nextEpoch), Interlocked.Increment(ref _incarnation));
        var weakOwner = new WeakReference<MusicInputObserver>(this);
        var native = _native;
        registration.Callback = (code, message, data) =>
        {
            if (weakOwner.TryGetTarget(out var owner)) return owner.OnKeyboard(registration, code, message, data);
            try { return native.CallNext(registration.Handle, code, message, data); } catch { return IntPtr.Zero; }
        };
        _registrations.Add(registration);
        Volatile.Write(ref _current, registration);
        _physicalKeys.BeginObservationEpoch(registration.Epoch);
        Publish(new(registration.Epoch, registration.Incarnation, ObservationHealth.Installing, Volatile.Read(ref _health).LastFailure));
        Interlocked.Increment(ref _nativeInFlight);
        try
        {
            registration.Handle = _native.Install(registration.Callback);
            if (registration.Handle == IntPtr.Zero) throw new InvalidOperationException("Keyboard hook installation returned no handle.");
            if (Environment.TickCount64 < deadlineMs && Volatile.Read(ref registration.Revoked) == 0 && Volatile.Read(ref _closing) == 0 && ReferenceEquals(Volatile.Read(ref _current), registration))
                Publish(new(registration.Epoch, registration.Incarnation, ObservationHealth.Tracking, Volatile.Read(ref _health).LastFailure));
            // A late installation remains retained and revoked; shutdown reports it as in flight
            // until this returns, and makes a bounded attempt to uninstall it on the hook thread.
            else
            {
                Interlocked.Exchange(ref registration.Revoked, 1);
                if (Environment.TickCount64 < deadlineMs) UninstallRegistration(registration, deadlineMs);
                else Publish(Volatile.Read(ref _health) with { Health = ObservationHealth.UnhookFailed,
                    DeadlineExceeded = true, LastFailure = "Hook installation returned after its deadline; revoked handle retained." });
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref registration.Revoked, 1);
            Fault(registration, ex, ObservationHealth.HookUnavailable);
            throw;
        }
        finally { Interlocked.Decrement(ref _nativeInFlight); }
    }

    private IntPtr OnKeyboard(Registration registration, int code, IntPtr message, IntPtr data)
    {
        Interlocked.Increment(ref _callbacks);
        try
        {
            if (code >= 0 && Volatile.Read(ref _closing) == 0 && Volatile.Read(ref registration.Revoked) == 0 &&
                ReferenceEquals(Volatile.Read(ref _current), registration))
            {
                var info = _native.ReadKeyboardData(data);
                bool down = message.ToInt64() is 0x100 or 0x104;
                bool up = message.ToInt64() is 0x101 or 0x105;
                if ((down || up) && !IsInjected(info.Flags, info.ExtraInfo))
                {
                    bool changed = _physicalKeys.Apply(registration.Epoch, (ushort)info.ScanCode, (ushort)info.VirtualKey, down, false, (info.Flags & 1) != 0);
                    // Keep the existing Ctrl+F12 music binding independent of bare F12.
                    if (changed && down && info.VirtualKey == 0x7B && !_physicalKeys.IsHeld(0x11) &&
                        !_physicalKeys.IsHeld(0x10) && !_physicalKeys.IsHeld(0x12))
                        Interlocked.Exchange(ref _pendingStop, 1);
                    if (down && info.VirtualKey is 0x1B or 0x12 or 0xA4 or 0xA5)
                        Interlocked.Exchange(ref _pendingUnlock, 1);
                    Interlocked.Increment(ref _physicalVersion);
                    Wake();
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref registration.Revoked, 1);
            // Exception formatting and notification scheduling are outside the guarantee of
            // native callback code. A second failure must still reach CallNext below.
            try { Fault(registration, ex); } catch { }
        }
        // No subscriber runs above. Even a malformed sample or failed subscriber cannot skip CallNext.
        try { return _native.CallNext(registration.Handle, code, message, data); }
        catch (Exception ex) { try { Fault(registration, ex); } catch { } return IntPtr.Zero; }
        finally { Interlocked.Decrement(ref _callbacks); }
    }

    public static bool IsInjected(uint flags, nuint marker) => (flags & 0x12) != 0 || marker == HardwareInputSimulator.MusicInputMarker;
    private void Fault(Registration registration, Exception error, ObservationHealth health = ObservationHealth.Faulted)
    {
        while (ReferenceEquals(Volatile.Read(ref _current), registration) && Volatile.Read(ref _closing) == 0)
        {
            var before = Volatile.Read(ref _health);
            var after = before with { Health = health, LastFailure = Describe(error) };
            if (ReferenceEquals(Interlocked.CompareExchange(ref _health, after, before), before))
            {
                Interlocked.Exchange(ref _pendingFailure, error);
                Wake();
                return;
            }
        }
    }
    private void Publish(ObservationHealthSnapshot snapshot) { Volatile.Write(ref _health, snapshot); Wake(); }
    private void Wake()
    {
        Interlocked.Increment(ref _wakeVersion);
        if (Interlocked.CompareExchange(ref _wakePending, 1, 0) == 0)
            ThreadPool.QueueUserWorkItem(_ => DispatchNotifications());
    }
    private void DispatchNotifications()
    {
        long version = Volatile.Read(ref _wakeVersion);
        try
        {
            if (Interlocked.Exchange(ref _pendingStop, 0) != 0) EmergencyStop?.Invoke();
            if (Interlocked.Exchange(ref _pendingUnlock, 0) != 0) ReleasePointer?.Invoke();
            bool observe = false;
            if (Volatile.Read(ref _closing) == 0 && IsTracking)
                try { observe = CanObserve?.Invoke() ?? false; } catch (Exception ex) { RecordSubscriberFailure(ex); }
            foreach (string key in MusicPhysicalKeys.Lanes)
            {
                bool down = observe && _physicalKeys.IsHeld((ushort)key[0]);
                if (_keys.Apply(key, down, false)) NotifyInput(key, down ? "down" : "up");
            }
            var error = Interlocked.Exchange(ref _pendingFailure, null);
            if (error != null) NotifyFailure(error);
            NotifyHealth();
            if (Volatile.Read(ref _closing) == 0 && IsTracking) RequestReleaseRecovery();
        }
        catch (Exception ex) { RecordSubscriberFailure(ex); }
        finally
        {
            Volatile.Write(ref _wakePending, 0);
            if (version != Volatile.Read(ref _wakeVersion)) Wake();
        }
    }
    private int _releaseWakePending;
    private void RequestReleaseRecovery()
    {
        if (Interlocked.CompareExchange(ref _releaseWakePending, 1, 0) == 0)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _releaseRecoveryTask, completion.Task);
            _ = RecoverReleasesAsync(completion);
        }
    }
    private async Task RecoverReleasesAsync(TaskCompletionSource completion)
    {
        long deadlineMs = Environment.TickCount64 + 2000;
        long version = Volatile.Read(ref _physicalVersion);
        try
        {
            do
            {
                version = Volatile.Read(ref _physicalVersion);
                await HardwareInputSimulator.RecoverDeferredReleasesAsync(deadlineMs)
                    .WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, Remaining(deadlineMs)))).ConfigureAwait(false);
            }
            while (version != Volatile.Read(ref _physicalVersion) && Environment.TickCount64 < deadlineMs && Volatile.Read(ref _closing) == 0);
        }
        catch (Exception ex) { RecordSubscriberFailure(ex); }
        finally
        {
            completion.TrySetResult();
            Volatile.Write(ref _releaseWakePending, 0);
            if (version != Volatile.Read(ref _physicalVersion) && Environment.TickCount64 < deadlineMs && Volatile.Read(ref _closing) == 0)
                RequestReleaseRecovery();
        }
    }
    private void NotifyInput(string key, string direction)
    {
        if (InputObserved is not { } handlers) return;
        foreach (Action<string, string, double> handler in handlers.GetInvocationList())
            try { handler(key, direction, MusicCaptureObserver.MonotonicMs); } catch (Exception ex) { RecordSubscriberFailure(ex); }
    }
    private void NotifyFailure(Exception error)
    {
        if (ObservationFailed is not { } handlers) return;
        foreach (Action<Exception> handler in handlers.GetInvocationList())
            try { handler(error); } catch (Exception ex) { RecordSubscriberFailure(ex); }
    }
    private void NotifyHealth()
    {
        if (HealthChanged is not { } handlers) return;
        var snapshot = HealthSnapshot;
        foreach (Action<ObservationHealthSnapshot> handler in handlers.GetInvocationList())
            try { handler(snapshot); } catch (Exception ex) { RecordSubscriberFailure(ex); }
    }
    private void RecordSubscriberFailure(Exception error)
    {
        // Keep evidence without recursively notifying a failing failure subscriber.
        var before = Volatile.Read(ref _health);
        Interlocked.CompareExchange(ref _health, before with { LastFailure = Describe(error) }, before);
    }

    public Task<ObservationHealthSnapshot> RecoverAsync(long deadlineMs)
    {
        lock (_tasks)
            return _recovery is { IsCompleted: false } ? _recovery : _recovery = RecoverCoreAsync(deadlineMs);
    }
    private async Task<ObservationHealthSnapshot> RecoverCoreAsync(long deadlineMs)
    {
        await Task.Yield();
        if (IsTracking) return HealthSnapshot;
        if (!await EnterLifecycleAsync(deadlineMs).ConfigureAwait(false)) return DeadlineSnapshot();
        try
        {
            if (IsTracking) return HealthSnapshot;
            for (int attempt = 0; attempt < 3 && Environment.TickCount64 < deadlineMs && Volatile.Read(ref _closing) == 0; attempt++)
            {
                var current = Volatile.Read(ref _current);
                if (current != null) Interlocked.Exchange(ref current.Revoked, 1);
                try
                {
                    await OnHookThreadAsync(() =>
                    {
                        bool uninstalled = true;
                        foreach (var registration in _registrations) uninstalled &= UninstallRegistration(registration, deadlineMs);
                        if (!uninstalled) throw new InvalidOperationException("Keyboard hook uninstallation failed; handle retained.");
                        InstallRegistration(deadlineMs);
                    }, deadlineMs).ConfigureAwait(false);
                    if (IsTracking) return HealthSnapshot;
                }
                catch (TimeoutException) { RevokeCurrent(); return DeadlineSnapshot(); }
                catch (Exception ex) { Publish(Volatile.Read(ref _health) with { LastFailure = Describe(ex) }); }
                int remaining = Remaining(deadlineMs);
                if (attempt < 2 && remaining > 0) await Task.Delay(Math.Min(10 << attempt, remaining)).ConfigureAwait(false);
            }
            return HealthSnapshot;
        }
        finally { ReleaseLifecycle(); }
    }

    public void RequestStop(long deadlineMs)
    {
        if (Interlocked.Exchange(ref _closing, 1) == 0)
        {
            RevokeCurrent();
            // Revoke the sampling epoch as well: a callback already past its entry fence
            // cannot overwrite any post-stop physical evidence.
            _physicalKeys.BeginObservationEpoch(Interlocked.Increment(ref _nextEpoch));
            Publish(Volatile.Read(ref _health) with { Health = ObservationHealth.Stopping });
        }
        lock (_tasks) _shutdown ??= StopCoreAsync(deadlineMs);
    }
    public Task<ObservationHealthSnapshot> ShutdownAsync(long deadlineMs)
    {
        RequestStop(deadlineMs);
        lock (_tasks) return _shutdown!;
    }
    private void RevokeCurrent()
    {
        var current = Volatile.Read(ref _current);
        if (current != null) Interlocked.Exchange(ref current.Revoked, 1);
    }
    private async Task<ObservationHealthSnapshot> StopCoreAsync(long deadlineMs)
    {
        await Task.Yield();
        if (!await EnterLifecycleAsync(deadlineMs).ConfigureAwait(false)) return DeadlineSnapshot();
        try
        {
            for (int attempt = 0; attempt < 3 && Environment.TickCount64 < deadlineMs; attempt++)
            {
                bool success = true;
                try
                {
                    await OnHookThreadAsync(() =>
                    {
                        foreach (var registration in _registrations) success &= UninstallRegistration(registration, deadlineMs);
                    }, deadlineMs).ConfigureAwait(false);
                }
                catch (TimeoutException) { return DeadlineSnapshot(); }
                catch (Exception ex) { success = false; Publish(Volatile.Read(ref _health) with { LastFailure = Describe(ex) }); }
                if (success)
                {
                    Publish(Volatile.Read(ref _health) with { Health = Volatile.Read(ref _disposed) != 0 ? ObservationHealth.Disposed : ObservationHealth.Stopped });
                    return HealthSnapshot;
                }
                int remaining = Remaining(deadlineMs);
                if (attempt < 2 && remaining > 0) await Task.Delay(Math.Min(10 << attempt, remaining)).ConfigureAwait(false);
            }
            return HealthSnapshot;
        }
        finally { ReleaseLifecycle(); }
    }
    private bool UninstallRegistration(Registration registration, long deadlineMs = long.MaxValue)
    {
        Interlocked.Exchange(ref registration.Revoked, 1);
        if (registration.Handle == IntPtr.Zero) return true;
        if (Environment.TickCount64 >= deadlineMs) throw new TimeoutException("Observation deadline exceeded before uninstallation; handle retained.");
        Interlocked.Increment(ref _nativeInFlight);
        try
        {
            if (!_native.Uninstall(registration.Handle))
            {
                Publish(Volatile.Read(ref _health) with { Health = ObservationHealth.UnhookFailed, LastFailure = "UnhookWindowsHookEx returned false; hook handle retained." });
                return false;
            }
            registration.Handle = IntPtr.Zero;
            return true;
        }
        catch (Exception ex)
        {
            Publish(Volatile.Read(ref _health) with { Health = ObservationHealth.UnhookFailed, LastFailure = Describe(ex) });
            throw;
        }
        finally { Interlocked.Decrement(ref _nativeInFlight); }
    }
    private async Task<bool> EnterLifecycleAsync(long deadlineMs)
    {
        int remaining = Remaining(deadlineMs);
        return remaining > 0 && await _lifecycle.WaitAsync(remaining).ConfigureAwait(false);
    }
    private Task OnHookThreadAsync(Action operation, long deadlineMs)
    {
        int remaining = Remaining(deadlineMs);
        if (remaining == 0) return Task.FromException(new TimeoutException("Observation deadline exceeded."));
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _postedOperation, completion.Task);
        void Run(object? unused)
        {
            if (Environment.TickCount64 >= deadlineMs) { completion.TrySetException(new TimeoutException("Observation deadline exceeded before native entry.")); return; }
            try { operation(); completion.TrySetResult(); } catch (Exception ex) { completion.TrySetException(ex); }
        }
        // The production Start call captures the UI synchronization context. The null-context
        // route is for injected in-memory natives; never silently move a real hook to a pool thread.
        try
        {
            if (_hookContext != null) _hookContext.Post(Run, null);
            else if (_native is MusicInputHookNative) completion.TrySetException(new InvalidOperationException("No message-pumping synchronization context is available for keyboard hook recovery."));
            else ThreadPool.QueueUserWorkItem(Run);
        }
        catch (Exception ex) { completion.TrySetException(ex); }
        return completion.Task.WaitAsync(TimeSpan.FromMilliseconds(remaining));
    }
    private void ReleaseLifecycle()
    {
        var operation = Volatile.Read(ref _postedOperation);
        if (operation.IsCompleted) _lifecycle.Release();
        else _ = operation.ContinueWith(completed => { _ = completed.Exception; _lifecycle.Release(); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private ObservationHealthSnapshot DeadlineSnapshot()
    {
        var snapshot = Volatile.Read(ref _health) with { DeadlineExceeded = true, LastFailure = "Observation lifecycle deadline exceeded; native operations or callbacks may remain in flight." };
        if (snapshot.IsObserving) snapshot = snapshot with { Health = ObservationHealth.Faulted };
        Publish(snapshot);
        return HealthSnapshot;
    }
    private static string Describe(Exception error) { try { return error.ToString(); } catch { return error.GetType().Name; } }
    private static int Remaining(long deadlineMs) => (int)Math.Clamp(deadlineMs - Environment.TickCount64, 0, int.MaxValue);
    public void Clear()
    {
        foreach (string key in _keys.Clear()) NotifyInput(key, "up");
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        RequestStop(Environment.TickCount64 + 2000);
    }
}
