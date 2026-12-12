using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.AutoPick;

public interface IAutoPickInputChannel : IDisposable
{
    bool IsBusy { get; }
    bool IsHolding => false;
    long LastKeyUpTimestamp { get; }
    bool IsCooldownReady(int cooldownMs);
    bool TryTrigger(string keyName, int holdDurationMs, int cooldownMs, IntPtr hwnd, bool runInBackground);
    bool TryTriggerHold(string keyName, int maxHoldDurationMs, int cooldownMs, IntPtr hwnd, bool runInBackground) =>
        TryTrigger(keyName, maxHoldDurationMs, cooldownMs, hwnd, runInBackground);
    void NotifyHoldComplete() { }
    void ForceReleaseAll();
    Task Completion => Task.CompletedTask;
    void RequestStop(long deadlineMs) => Dispose();
}

/// <summary>Injectable input boundary. A channel never falls back to native input when a boundary is supplied.</summary>
public interface IAutoPickKeySender
{
    bool Down(InputOwner owner, string keyName, IntPtr hwnd, bool runInBackground);
    bool Up(InputOwner owner, string keyName, IntPtr hwnd, bool runInBackground);
    bool ReleaseOwned(InputOwner owner);
}

/// <summary>One pickup lifecycle at a time, with a separate ownership lease for every queued task.</summary>
public sealed class AutoPickInputChannel : IAutoPickInputChannel
{
    private sealed class HardwareKeySender : IAutoPickKeySender
    {
        public bool Down(InputOwner owner, string keyName, IntPtr hwnd, bool runInBackground) =>
            runInBackground && hwnd != IntPtr.Zero
                ? HardwareInputSimulator.SendBackgroundKey(owner, hwnd, keyName, false)
                : HardwareInputSimulator.SendKey(owner, HardwareInputSimulator.GetScancode(keyName),
                    HardwareInputSimulator.GetVirtualKey(keyName), false);

        public bool Up(InputOwner owner, string keyName, IntPtr hwnd, bool runInBackground) => ReleaseOwned(owner);

        public bool ReleaseOwned(InputOwner owner)
        {
            HardwareInputSimulator.ReleaseOwnedKeys(owner);
            return !HardwareInputSimulator.HasOwnedKeys(owner);
        }
    }

    private readonly ILogger? _logger;
    private readonly Func<bool>? _suppressCheck;
    private readonly Func<string, int, IntPtr, bool, Task>? _customExecutor;
    private readonly IAutoPickKeySender? _keySender;
    private readonly Action<Func<Task>> _scheduleTask;
    private readonly object _gate = new();
    private readonly HashSet<InputOwner> _pendingOwners = [];
    private InputOwner? _activeOwner;
    private CancellationTokenSource? _activeHoldCts;
    private long _generation;
    private bool _disposed;
    private int _isBusyFlag;
    private int _isHoldingFlag;
    private long _lastKeyUpTimestamp;
    private int _closing;
    private int _workers;
    private int _cleanupFinished;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Completion => _completion.Task;

    public bool IsBusy => Volatile.Read(ref _isBusyFlag) == 1;
    public bool IsHolding => Volatile.Read(ref _isHoldingFlag) == 1;
    public long LastKeyUpTimestamp => Volatile.Read(ref _lastKeyUpTimestamp);

    public AutoPickInputChannel(
        ILogger? logger = null,
        Func<bool>? suppressCheck = null,
        Func<string, int, IntPtr, bool, Task>? customExecutor = null,
        IAutoPickKeySender? keySender = null,
        Action<Func<Task>>? scheduleTask = null)
    {
        _logger = logger;
        _suppressCheck = suppressCheck;
        _customExecutor = customExecutor;
        // The legacy custom executor is a complete test boundary, including cleanup.
        // Its Dispose/ForceRelease must not escape into static native input.
        _keySender = keySender ?? (customExecutor == null ? new HardwareKeySender() : null);
        _scheduleTask = scheduleTask ?? (work => { _ = Task.Run(work); });
    }

    public bool IsCooldownReady(int cooldownMs)
    {
        if (IsBusy) return false;
        long lastUp = Volatile.Read(ref _lastKeyUpTimestamp);
        return lastUp == 0 || (Stopwatch.GetTimestamp() - lastUp) * 1000.0 / Stopwatch.Frequency >= cooldownMs;
    }

    public bool TryTrigger(string keyName, int holdDurationMs, int cooldownMs, IntPtr hwnd, bool runInBackground)
    {
        return TryTriggerCore(keyName, holdDurationMs, cooldownMs, hwnd, runInBackground, isHoldUntilSignal: false);
    }

    public bool TryTriggerHold(string keyName, int maxHoldDurationMs, int cooldownMs, IntPtr hwnd, bool runInBackground)
    {
        return TryTriggerCore(keyName, maxHoldDurationMs, cooldownMs, hwnd, runInBackground, isHoldUntilSignal: true);
    }

    public void NotifyHoldComplete()
    {
        CancellationTokenSource? holdCts;
        lock (_gate)
        {
            holdCts = _activeHoldCts;
        }

        if (holdCts != null)
        {
            try { holdCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private bool TryTriggerCore(string keyName, int holdDurationMs, int cooldownMs, IntPtr hwnd, bool runInBackground, bool isHoldUntilSignal)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _closing) != 0 || _disposed || _suppressCheck?.Invoke() == true || !IsCooldownReady(cooldownMs)) return false;
            // A failed previous Up remains ours. Retry only our own leases and refuse new
            // work until they are resolved, rather than masking a held key with a new task.
            RetryPendingReleases();
            if (_pendingOwners.Count != 0 || !IsCooldownReady(cooldownMs)) return false;

            var owner = new InputOwner("AutoPick");
            var holdCts = isHoldUntilSignal ? new CancellationTokenSource() : null;
            long generation = _generation;
            _activeOwner = owner;
            _activeHoldCts = holdCts;
            _pendingOwners.Add(owner);
            Volatile.Write(ref _isBusyFlag, 1);
            Volatile.Write(ref _isHoldingFlag, isHoldUntilSignal ? 1 : 0);
            Interlocked.Increment(ref _workers);
            try
            {
                _scheduleTask(() => ExecuteAsync(owner, generation, keyName, holdDurationMs, hwnd, runInBackground, holdCts));
                return true;
            }
            catch (Exception ex)
            {
                _pendingOwners.Remove(owner);
                _activeOwner = null;
                _activeHoldCts = null;
                holdCts?.Dispose();
                Volatile.Write(ref _isBusyFlag, 0);
                Volatile.Write(ref _isHoldingFlag, 0);
                Interlocked.Decrement(ref _workers);
                TryCompleteStop();
                _logger?.LogError(ex, "AutoPickInputChannel: 排队输入任务失败");
                return false;
            }
        }
    }

    private async Task ExecuteAsync(InputOwner owner, long generation, string keyName, int holdDurationMs,
        IntPtr hwnd, bool runInBackground, CancellationTokenSource? holdCts)
    {
        bool downSent = false;
        int clampedHoldMs = holdCts != null
            ? Math.Clamp(holdDurationMs, 100, 1500)
            : Math.Clamp(holdDurationMs, 20, 500);
        try
        {
            Task? customTask = null;
            lock (_gate)
            {
                // Validation and the synchronous Down share the channel gate with
                // invalidation. A queued old task cannot resume after suppression ends.
                if (Volatile.Read(ref _closing) != 0 || _disposed || generation != Interlocked.Read(ref _generation) || _suppressCheck?.Invoke() == true) return;
                if (_customExecutor != null)
                    customTask = _customExecutor(keyName, clampedHoldMs, hwnd, runInBackground);
                else
                    downSent = _keySender!.Down(owner, keyName, hwnd, runInBackground);
            }
            if (customTask != null)
            {
                await customTask;
            }
            else if (downSent)
            {
                if (holdCts != null)
                {
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, holdCts.Token);
                    await Task.Delay(clampedHoldMs, linkedCts.Token);
                }
                else
                {
                    await Task.Delay(clampedHoldMs, _stop.Token);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested || holdCts?.IsCancellationRequested == true) { }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AutoPickInputChannel: 执行按键模拟异常 '{Key}'", keyName);
        }
        finally
        {
            lock (_gate)
            {
                bool released = _keySender == null;
                try
                {
                    if (_keySender != null)
                        released = downSent ? _keySender.Up(owner, keyName, hwnd, runInBackground) : _keySender.ReleaseOwned(owner);
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "AutoPickInputChannel: 释放失败，保留输入所有权供重试");
                }
                if (released && _pendingOwners.Remove(owner))
                    Volatile.Write(ref _lastKeyUpTimestamp, Stopwatch.GetTimestamp());
                // A canceled task's finally may finish after a newer task starts. Its
                // lease may be released, but it must not reset the new task's busy flag.
                if (ReferenceEquals(_activeOwner, owner))
                {
                    _activeOwner = null;
                    _activeHoldCts = null;
                    Volatile.Write(ref _isBusyFlag, 0);
                    Volatile.Write(ref _isHoldingFlag, 0);
                }
            }
            holdCts?.Dispose();
            if (_keySender is HardwareKeySender) HardwareInputSimulator.RetireOwner(owner);
            Interlocked.Decrement(ref _workers);
            TryCompleteStop();
        }
    }

    private void RetryPendingReleases()
    {
        foreach (var owner in new List<InputOwner>(_pendingOwners))
        {
            try
            {
                if ((_keySender == null || _keySender.ReleaseOwned(owner)) && _pendingOwners.Remove(owner))
                    Volatile.Write(ref _lastKeyUpTimestamp, Stopwatch.GetTimestamp());
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "AutoPickInputChannel: 清理失败，保留输入所有权供重试");
            }
        }
    }

    public void ForceReleaseAll()
    {
        CancellationTokenSource? holdCts;
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            holdCts = _activeHoldCts;
            _activeHoldCts = null;
            _activeOwner = null;
            RetryPendingReleases();
            Volatile.Write(ref _isBusyFlag, 0);
            Volatile.Write(ref _isHoldingFlag, 0);
        }

        if (holdCts != null)
        {
            try { holdCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        RequestStop(Environment.TickCount64 + 2000);
    }

    public void RequestStop(long deadlineMs)
    {
        // Freeze must never wait for a Down/native sender holding the channel gate.
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        Interlocked.Increment(ref _generation);
        _ = _stop.CancelAsync();
        _ = Task.Run(() =>
        {
            try
            {
                lock (_gate)
                {
                    _disposed = true;
                    if (Environment.TickCount64 < deadlineMs) RetryPendingReleases();
                    _activeOwner = null;
                    _activeHoldCts = null;
                    Volatile.Write(ref _isBusyFlag, 0);
                    Volatile.Write(ref _isHoldingFlag, 0);
                }
            }
            finally { Volatile.Write(ref _cleanupFinished, 1); TryCompleteStop(); }
        });
    }

    private void TryCompleteStop()
    {
        if (Volatile.Read(ref _closing) != 0 && Volatile.Read(ref _cleanupFinished) != 0 && Volatile.Read(ref _workers) == 0)
            _completion.TrySetResult();
    }
}
