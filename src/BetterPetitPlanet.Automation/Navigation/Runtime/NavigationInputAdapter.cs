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
    private int _scopeCount;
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

    public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
        ValueTask.FromResult<IAsyncDisposable>(BeginInput(keys, ct));

    private PressScope BeginInput(KeyMask keys, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lease is null)
            {
                _lease = _arbiter.TryAcquire(_ownerId, _priority, LeaseTTL, _windows.GetSnapshot())
                    ?? throw new InvalidOperationException("InputLeaseDenied");
                Interlocked.Increment(ref _viewportRevision);
            }
            else if (!_arbiter.TryRenew(_lease, LeaseTTL))
            {
                ReleaseAll();
                throw new InvalidOperationException("InputLeaseLost");
            }

            var lease = _lease;
            _scopeCount++;
            try
            {
                foreach (var (bit, action) in ActionMap)
                {
                    if (!keys.HasFlag(bit)) continue;
                    int count = _heldActions.GetValueOrDefault(action);
                    if (count == 0 && !_arbiter.ActionDown(lease, action))
                        throw new InvalidOperationException($"InputDenied:{action}");
                    _heldActions[action] = count + 1;
                }
                if (keys.HasFlag(KeyMask.LeftMouse))
                {
                    if (_heldLeftMouse == 0 && !_arbiter.LeftDown(lease))
                        throw new InvalidOperationException("InputDenied:LeftMouse");
                    _heldLeftMouse++;
                }
                if (keys.HasFlag(KeyMask.RightMouse) && !_arbiter.RightClick(lease))
                    throw new InvalidOperationException("InputDenied:RightMouse");
                return new PressScope(this, lease, keys, ct);
            }
            catch
            {
                ReleaseAll();
                throw;
            }
        }
    }

    public async Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
    {
        using var scope = BeginInput(keys, ct);
        var remaining = duration;
        var renewSlice = TimeSpan.FromMilliseconds(1500);
        while (remaining > TimeSpan.Zero)
        {
            var slice = remaining > renewSlice ? renewSlice : remaining;
            await Task.Delay(slice, _clock, ct).ConfigureAwait(false);
            remaining -= slice;
            // A guard or focus loss can revoke even a short tap during its last delay.
            Renew(scope.Lease, ct);
        }
    }

    public async Task ClickAsync(Uv target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = BeginInput(KeyMask.None, ct);
        var lease = scope.Lease;
        if (!_arbiter.MoveCursorNormalized(lease, target.X, target.Y))
            throw new InvalidOperationException("InputDenied:MoveCursor");
        await Task.Delay(TimeSpan.FromMilliseconds(35), _clock, ct).ConfigureAwait(false);
        Renew(lease, ct);
        if (!_arbiter.LeftClick(lease))
            throw new InvalidOperationException("InputDenied:LeftClick");
    }

    public async Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (detents == 0) return;
        using var scope = BeginInput(KeyMask.None, ct);
        var lease = scope.Lease;
        if (!_arbiter.MoveCursorNormalized(lease, target.X, target.Y))
            throw new InvalidOperationException("InputDenied:MoveCursor");
        await Task.Delay(TimeSpan.FromMilliseconds(20), _clock, ct).ConfigureAwait(false);

        int count = Math.Abs(detents);
        int step = Math.Sign(detents);
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Renew(lease, ct);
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
        using var scope = BeginInput(KeyMask.None, ct);
        var lease = scope.Lease;
        bool ok = _arbiter.MoveCursorRelative(lease, dxCounts, dyCounts);
        return Task.FromResult(ok ? (dxCounts != 0 ? dxCounts : dyCounts) : 0);
    }

    public Task ReleaseAsync()
    {
        lock (_gate) ReleaseAll();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            ReleaseAll();
        }
        return ValueTask.CompletedTask;
    }

    private void ReleaseAll()
    {
        var lease = _lease;
        _lease = null;
        _scopeCount = _heldLeftMouse = 0;
        _heldActions.Clear();
        lease?.Dispose();
    }

    private void Renew(InputLease lease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_arbiter.TryRenew(lease, LeaseTTL))
            throw new InvalidOperationException("InputLeaseLost");
    }

    private void EndInput(InputLease lease, KeyMask keys)
    {
        lock (_gate)
        {
            // A delayed disposal after cancellation must not touch a subsequent lease.
            if (!ReferenceEquals(_lease, lease)) return;
            if (--_scopeCount == 0)
            {
                ReleaseAll();
                return;
            }
            for (int i = ActionMap.Length - 1; i >= 0; i--)
            {
                var (bit, action) = ActionMap[i];
                if (!keys.HasFlag(bit)) continue;
                if (--_heldActions[action] == 0)
                {
                    _heldActions.Remove(action);
                    _arbiter.ActionUp(lease, action);
                }
            }
            if (keys.HasFlag(KeyMask.LeftMouse) && --_heldLeftMouse == 0)
                _arbiter.LeftUp(lease);
        }
    }

    private sealed class PressScope : IAsyncDisposable, IDisposable
    {
        private readonly NavigationInputAdapter _owner;
        private readonly KeyMask _keys;
        private readonly CancellationTokenRegistration _registration;
        private int _released;
        public InputLease Lease { get; }

        public PressScope(NavigationInputAdapter owner, InputLease lease, KeyMask keys, CancellationToken ct)
        {
            _owner = owner;
            Lease = lease;
            _keys = keys;
            _registration = ct.Register(static state => ((PressScope)state!).Dispose(), this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            _registration.Unregister();
            _owner.EndInput(Lease, _keys);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
