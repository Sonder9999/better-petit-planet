using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record Arrival(
    NavGoal Goal,
    TwinFrame Pose,
    PositionFix? Fix,
    double ErrorCells,
    bool IsSafeStand);

public interface INavigationSession : IAsyncDisposable
{
    INavGridProvider Grid { get; }
    TwinFrame Current { get; }
    bool SupportsViewTravel => false;
    Task<Arrival> NavigateAsync(NavGoal goal, RoutePolicy policy, CancellationToken ct);
    Task ExecuteAsync(RouteRequest route, Func<Arrival, CancellationToken, Task> onArrival, CancellationToken ct);
    Task WithViewAsync(double worldYawDeg, Func<CancellationToken, Task> action, CancellationToken ct);
    Task WithContinuousViewAsync(Func<Func<double, CancellationToken, Task>, CancellationToken, Task> action, CancellationToken ct) =>
        action((_, _) => Task.CompletedTask, ct);
}

/// <summary>
/// Single-threaded serialized navigation session (Section 5.1).
/// Guards against recursive navigation inside arrival callbacks, manages reversible camera scopes,
/// and guarantees full input drain on DisposeAsync.
/// </summary>
public sealed class NavigationSession : INavigationSession
{
    private readonly INavInput _input;
    private readonly INavigationDigitalTwin _twin;
    private readonly RouteExecutor _executor;
    private readonly ReversibleCamera _camera;
    private readonly string _profileId;
    private readonly SemaphoreSlim _navGate = new(1, 1);
    private readonly AsyncLocal<bool> _inCallback = new();
    private int _disposed;

    public INavGridProvider Grid { get; }
    public TwinFrame Current => _twin.Current;
    public bool SupportsViewTravel => true;
    public int MapOpens => _executor.MapOpens;

    public NavigationSession(
        INavGridProvider grid,
        INavInput input,
        INavigationDigitalTwin twin,
        RouteExecutor executor,
        ReversibleCamera camera,
        string profileId)
    {
        Grid = grid ?? throw new ArgumentNullException(nameof(grid));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _twin = twin ?? throw new ArgumentNullException(nameof(twin));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _profileId = string.IsNullOrWhiteSpace(profileId) ? "CN-0.2" : profileId;
    }

    public async Task<Arrival> NavigateAsync(NavGoal goal, RoutePolicy policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(policy);

        Arrival? result = null;
        var request = new RouteRequest(Current, ImmutableArray.Create(goal), policy, _profileId);
        await ExecuteAsync(request, (arrival, _) =>
        {
            result = arrival;
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);

        return result ?? throw new InvalidOperationException($"Navigation did not produce an arrival for {goal.Cell}.");
    }

    public async Task ExecuteAsync(
        RouteRequest route,
        Func<Arrival, CancellationToken, Task> onArrival,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);
        ThrowIfDisposed();
        if (_inCallback.Value)
            throw new InvalidOperationException("Recursive navigation inside an arrival callback is forbidden.");

        await _navGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var exec = await _executor.ExecuteAsync(route, async (arrival, token) =>
            {
                if (onArrival is null) return;
                bool prev = _inCallback.Value;
                _inCallback.Value = true;
                try
                {
                    await onArrival(arrival, token).ConfigureAwait(false);
                }
                finally
                {
                    _inCallback.Value = prev;
                }
            }, ct).ConfigureAwait(false);

            if (!exec.Succeeded)
                throw new InvalidOperationException($"RouteExecutionFailed:{exec.FailureCode ?? "Unknown"}");
        }
        finally
        {
            _navGate.Release();
        }
    }

    public async Task WithViewAsync(double worldYawDeg, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!double.IsFinite(worldYawDeg))
            throw new ArgumentOutOfRangeException(nameof(worldYawDeg));
        ThrowIfDisposed();

        double delta = NavMath.Wrap180(worldYawDeg - Current.State.CameraYawDeg);
        CameraReceipt? receipt = null;
        bool needTurn = Math.Abs(delta) > 1e-3;

        if (needTurn)
        {
            double beforeYaw = Current.State.CameraYawDeg;
            receipt = await _camera.TurnAsync(delta, ct).ConfigureAwait(false);
            _executor.RecordCamera(receipt, "Turn");
            Serilog.Log.Information("Camera Turn reason=WithView from={Before:F1} to={Target:F1} delta={Delta:F1} netDx={NetDx}",
                beforeYaw, worldYawDeg, delta, receipt.NetDx);
        }

        bool completedNormally = false;
        try
        {
            await action(ct).ConfigureAwait(false);
            completedNormally = !ct.IsCancellationRequested;
        }
        finally
        {
            // Never counter-rotate on cancellation (Section 4.3); only restore on normal completion.
            if (completedNormally && receipt is not null)
            {
                double beforeRestore = Current.State.CameraYawDeg;
                var restored = await _camera.RestoreAsync(receipt, ct).ConfigureAwait(false);
                _executor.RecordCamera(restored, "Restore");
                Serilog.Log.Information("Camera Restore reason=WithViewExit from={Before:F1} to={After:F1} netDx={NetDx}",
                    beforeRestore, Current.State.CameraYawDeg, restored.NetDx);
            }
        }
    }

    public async Task WithContinuousViewAsync(
        Func<Func<double, CancellationToken, Task>, CancellationToken, Task> action,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        ThrowIfDisposed();

        async Task FaceViewAsync(double worldYawDeg, CancellationToken token)
        {
            if (!double.IsFinite(worldYawDeg))
                throw new ArgumentOutOfRangeException(nameof(worldYawDeg));
            double delta = NavMath.Wrap180(worldYawDeg - Current.State.CameraYawDeg);
            if (Math.Abs(delta) <= 1e-3) return;

            double beforeYaw = Current.State.CameraYawDeg;
            var receipt = await _camera.TurnAsync(delta, token).ConfigureAwait(false);
            _executor.RecordCamera(receipt, "Turn");
            Serilog.Log.Information("Camera Turn reason=CoastView from={Before:F1} to={Target:F1} delta={Delta:F1} netDx={NetDx}",
                beforeYaw, worldYawDeg, delta, receipt.NetDx);
        }

        bool completedNormally = false;
        try
        {
            await action(FaceViewAsync, ct).ConfigureAwait(false);
            completedNormally = !ct.IsCancellationRequested;
        }
        finally
        {
            if (completedNormally && _camera.PendingDepth > 0)
            {
                double beforeRestore = Current.State.CameraYawDeg;
                var restored = await _camera.RestoreToNorthShortestAsync(ct).ConfigureAwait(false);
                if (restored is not null)
                {
                    _executor.RecordCamera(restored, "Restore");
                    Serilog.Log.Information("Camera Restore reason=CoastViewExit from={Before:F1} to={After:F1} netDx={NetDx}",
                        beforeRestore, Current.State.CameraYawDeg, restored.NetDx);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            await _input.ReleaseAsync().ConfigureAwait(false);
        }
        finally
        {
            _navGate.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(NavigationSession));
    }
}
