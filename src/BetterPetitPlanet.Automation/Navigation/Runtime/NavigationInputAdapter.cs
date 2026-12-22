using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;

namespace BetterPetitPlanet.Automation.Navigation.Runtime;

/// <summary>
/// Implements INavInput strictly over BetterPetitPlanet.Input (IInputArbiter + InputLease + GameAction).
/// Zero native P/Invoke; guarantees every pressed action/button is released on dispose, cancel, or stop.
/// </summary>
public sealed class NavigationInputAdapter : INavInput
{
    private static readonly TimeSpan LeaseTTL = TimeSpan.FromSeconds(4);

    private static readonly (KeyMask Bit, GameAction Action)[] ActionMap =
    [
        (KeyMask.W, GameAction.MoveForward),
        (KeyMask.A, GameAction.MoveLeft),
        (KeyMask.S, GameAction.MoveBackward),
        (KeyMask.D, GameAction.MoveRight),
        (KeyMask.Shift, GameAction.Sprint),
        (KeyMask.Ctrl, GameAction.SlowWalk),
        (KeyMask.Space, GameAction.Jump),
        (KeyMask.Tab, GameAction.ToolWheel),
        (KeyMask.F, GameAction.Interact),
        (KeyMask.Z, GameAction.EatFood),
        (KeyMask.M, GameAction.ToggleMap),
        (KeyMask.Esc, GameAction.Cancel)
    ];

    private readonly IInputArbiter _arbiter;
    private readonly IGameWindowMonitor _windows;
    private readonly TimeProvider _clock;
    private readonly string _ownerId;
    private readonly InputPriority _priority;
    private readonly object _gate = new();
    private readonly Dictionary<GameAction, int> _heldActions = [];
    private int _heldLeftMouse;
    private InputLease? _lease;
    private long _viewportRevision;
    private bool _disposed;

    public NavigationInputAdapter(
        IInputArbiter arbiter,
        IGameWindowMonitor windows,
        CameraCalibrationConfig camera,
        TimeProvider? clock = null,
        string ownerId = "navigation",
        InputPriority priority = InputPriority.NormalAction)
    {
        _arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        Camera = (camera ?? new CameraCalibrationConfig()).Sanitize();
        _clock = clock ?? TimeProvider.System;
        _ownerId = string.IsNullOrWhiteSpace(ownerId) ? "navigation" : ownerId;
        _priority = priority;
    }

    public InputMode Mode { get; set; } = InputMode.World;
    public CameraCalibrationConfig Camera { get; }

    public NormalizedViewport Viewport
    {
        get
        {
            var snap = _windows.GetSnapshot();
            var rect = snap.ClientScreenRect;
            int dpi = (int)Math.Max(96, Math.Round((snap.DPIScale > 0 ? snap.DPIScale : 1.0) * 96.0));
            return new NormalizedViewport(rect.X, rect.Y, rect.Width, rect.Height, dpi, _viewportRevision);
        }
    }

    public bool HasPendingInputs
    {
        get
        {
            lock (_gate)
            {
                return _heldActions.Count > 0 || _heldLeftMouse > 0 || _arbiter.PendingReleaseCount > 0;
            }
        }
    }

    public bool IsPausedForFocus
    {
        get
        {
            var snap = _windows.GetSnapshot();
            return snap.Handle == 0 || !snap.IsForeground || snap.IsMinimized;
        }
    }

    public async Task WaitForFocusAsync(CancellationToken ct)
    {
        while (IsPausedForFocus)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(150), _clock, ct).ConfigureAwait(false);
        }
        await Task.Delay(TimeSpan.FromMilliseconds(350), _clock, ct).ConfigureAwait(false);
    }

    public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lease = EnsureLease();
        var pressedActions = new List<GameAction>();
        bool pressedLeft = false;

        try
        {
            foreach (var (bit, action) in ActionMap)
            {
                if (!keys.HasFlag(bit)) continue;
                lock (_gate)
                {
                    if (_heldActions.TryGetValue(action, out int count))
                    {
                        _heldActions[action] = count + 1;
                    }
                    else
                    {
                        if (!_arbiter.ActionDown(lease, action))
                            throw new InvalidOperationException($"InputDenied:{action}");
                        _heldActions[action] = 1;
                    }
                }
                pressedActions.Add(action);
            }

            if (keys.HasFlag(KeyMask.LeftMouse))
            {
                lock (_gate)
                {
                    if (_heldLeftMouse > 0)
                    {
                        _heldLeftMouse++;
                    }
                    else
                    {
                        if (!_arbiter.LeftDown(lease))
                            throw new InvalidOperationException("InputDenied:LeftMouse");
                        _heldLeftMouse = 1;
                    }
                }
                pressedLeft = true;
            }

            if (keys.HasFlag(KeyMask.RightMouse))
            {
                if (!_arbiter.RightClick(lease))
                    throw new InvalidOperationException("InputDenied:RightMouse");
            }
        }
        catch
        {
            ReleaseSubset(pressedActions, pressedLeft);
            throw;
        }

        return ValueTask.FromResult<IAsyncDisposable>(new PressScope(this, pressedActions, pressedLeft));
    }

    public async Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
    {
        await using (await PressAsync(keys, ct).ConfigureAwait(false))
        {
            if (duration > TimeSpan.Zero)
            {
                var remaining = duration;
                var renewSlice = TimeSpan.FromMilliseconds(1500);
                while (remaining > TimeSpan.Zero)
                {
                    var slice = remaining > renewSlice ? renewSlice : remaining;
                    await Task.Delay(slice, _clock, ct).ConfigureAwait(false);
                    remaining -= slice;
                    if (remaining > TimeSpan.Zero)
                        RenewIfActive();
                }
            }
        }
    }

    public async Task ClickAsync(Uv target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lease = EnsureLease();
        if (!_arbiter.MoveCursorNormalized(lease, target.X, target.Y))
            throw new InvalidOperationException("InputDenied:MoveCursor");
        await Task.Delay(TimeSpan.FromMilliseconds(35), _clock, ct).ConfigureAwait(false);
        lease = EnsureLease();
        if (!_arbiter.LeftClick(lease))
            throw new InvalidOperationException("InputDenied:LeftClick");
    }

    public async Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (detents == 0) return;
        var lease = EnsureLease();
        if (!_arbiter.MoveCursorNormalized(lease, target.X, target.Y))
            throw new InvalidOperationException("InputDenied:MoveCursor");
        await Task.Delay(TimeSpan.FromMilliseconds(20), _clock, ct).ConfigureAwait(false);

        int count = Math.Abs(detents);
        int step = Math.Sign(detents);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            lease = EnsureLease();
            if (!_arbiter.ScrollWheel(lease, step))
                throw new InvalidOperationException("InputDenied:ScrollWheel");
            if (i + 1 < count && spacing > TimeSpan.Zero)
                await Task.Delay(spacing, _clock, ct).ConfigureAwait(false);
        }
    }

    public Task<int> MoveRelativeRawAsync(int dxCounts, int dyCounts, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (dxCounts == 0 && dyCounts == 0)
            return Task.FromResult(0);
        var lease = EnsureLease();
        bool ok = _arbiter.MoveCursorRelative(lease, dxCounts, dyCounts);
        return Task.FromResult(ok ? (dxCounts != 0 ? dxCounts : dyCounts) : 0);
    }

    public Task ReleaseAsync()
    {
        InputLease? lease;
        lock (_gate)
        {
            lease = _lease;
            _lease = null;
            _heldActions.Clear();
            _heldLeftMouse = 0;
        }
        lease?.Dispose();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await ReleaseAsync().ConfigureAwait(false);
    }

    private InputLease EnsureLease()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_lease is not null && _arbiter.TryRenew(_lease, LeaseTTL))
                return _lease;

            _lease?.Dispose();
            _lease = null;
            var snap = _windows.GetSnapshot();
            _lease = _arbiter.TryAcquire(_ownerId, _priority, LeaseTTL, snap)
                ?? throw new InvalidOperationException("InputLeaseDenied");
            Interlocked.Increment(ref _viewportRevision);
            return _lease;
        }
    }

    private void RenewIfActive()
    {
        lock (_gate)
        {
            if (_lease is not null)
                _arbiter.TryRenew(_lease, LeaseTTL);
        }
    }

    private void ReleaseSubset(List<GameAction> actions, bool releaseLeft)
    {
        lock (_gate)
        {
            var lease = _lease;
            for (int i = actions.Count - 1; i >= 0; i--)
            {
                var action = actions[i];
                if (!_heldActions.TryGetValue(action, out int count)) continue;
                if (count <= 1)
                {
                    _heldActions.Remove(action);
                    if (lease is not null)
                        _arbiter.ActionUp(lease, action);
                }
                else
                {
                    _heldActions[action] = count - 1;
                }
            }

            if (releaseLeft && _heldLeftMouse > 0)
            {
                _heldLeftMouse--;
                if (_heldLeftMouse == 0 && lease is not null)
                    _arbiter.LeftUp(lease);
            }
        }
    }

    private sealed class PressScope(NavigationInputAdapter owner, List<GameAction> actions, bool leftMouse) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.ReleaseSubset(actions, leftMouse);
            return ValueTask.CompletedTask;
        }
    }
}
