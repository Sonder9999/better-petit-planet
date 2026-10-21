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
    long LastKeyUpTimestamp { get; }
    bool IsCooldownReady(int cooldownMs);
    bool TryTrigger(string keyName, int holdDurationMs, int cooldownMs, IntPtr hwnd, bool runInBackground);
    void ForceReleaseAll();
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
    private long _generation;
    private bool _disposed;
    private int _isBusyFlag;
    private long _lastKeyUpTimestamp;

    public bool IsBusy => Volatile.Read(ref _isBusyFlag) == 1;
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
        lock (_gate)
        {
            if (_disposed || _suppressCheck?.Invoke() == true || !IsCooldownReady(cooldownMs)) return false;
            // A failed previous Up remains ours. Retry only our own leases and refuse new
            // work until they are resolved, rather than masking a held key with a new task.
            RetryPendingReleases();
            if (_pendingOwners.Count != 0 || !IsCooldownReady(cooldownMs)) return false;

            var owner = new InputOwner("AutoPick");
            long generation = _generation;
            _activeOwner = owner;
            _pendingOwners.Add(owner);
            Volatile.Write(ref _isBusyFlag, 1);
            try
            {
                _scheduleTask(() => ExecuteAsync(owner, generation, keyName, holdDurationMs, hwnd, runInBackground));
                return true;
            }
            catch (Exception ex)
            {
                _pendingOwners.Remove(owner);
                _activeOwner = null;
                Volatile.Write(ref _isBusyFlag, 0);
                _logger?.LogError(ex, "AutoPickInputChannel: 排队输入任务失败");
                return false;
            }
        }
    }

    private async Task ExecuteAsync(InputOwner owner, long generation, string keyName, int holdDurationMs,
        IntPtr hwnd, bool runInBackground)
    {
        bool downSent = false;
        try
        {
            Task? customTask = null;
            lock (_gate)
            {
                // Validation and the synchronous Down share the channel gate with
                // invalidation. A queued old task cannot resume after suppression ends.
                if (_disposed || generation != _generation || _suppressCheck?.Invoke() == true) return;
                if (_customExecutor != null)
                    customTask = _customExecutor(keyName, Math.Clamp(holdDurationMs, 20, 500), hwnd, runInBackground);
                else
                    downSent = _keySender!.Down(owner, keyName, hwnd, runInBackground);
            }
            if (customTask != null) await customTask;
            else if (downSent) await Task.Delay(Math.Clamp(holdDurationMs, 20, 500));
        }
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
                    Volatile.Write(ref _isBusyFlag, 0);
                }
            }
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
        lock (_gate)
        {
            _generation++;
            _activeOwner = null;
            RetryPendingReleases();
            Volatile.Write(ref _isBusyFlag, 0);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ForceReleaseAll();
        }
    }
}
