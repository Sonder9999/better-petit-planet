using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Primitives;

/// <summary>Hands off each pan or pointer action to the host and waits for its input receipt.</summary>
public sealed class MapScannerInput(TimeProvider clock, IInputActivityMonitor? activity = null,
    IGameWindowMonitor? windows = null)
{
    private const int CursorDriftTolerancePx = 10;
    private Request? _pending;
    private sealed class LostGestureLease() : InvalidOperationException("MapInputLeaseLost");

    // A paused worker may outlive its lease. Restart from pointer placement on fresh
    // map evidence, never continue an interrupted drag or replay an accepted click.
    private async Task<T> RetryGestureAsync<T>(Func<Task<T>> gesture, CancellationToken stop)
    {
        for (int attempt = 0; ; attempt++)
        {
            stop.ThrowIfCancellationRequested();
            try { return await gesture().ConfigureAwait(false); }
            catch (LostGestureLease) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), clock, stop).ConfigureAwait(false);
            }
        }
    }

    public volatile bool Opening = true;
    public bool TogglePending => Volatile.Read(ref _pending)?.Command.Action == GameAction.ToggleMap;
    internal bool AwaitingPointerRelease => Volatile.Read(ref _pending) is
        { Submitted: true, Command.Kind: AutomationCommandKind.ReleaseLeft };

    public async Task WaitForMouseSettledAsync(int maxWaitMs, CancellationToken stop)
    {
        if (activity is null || windows is null)
            return;
        int budgetMs = Math.Clamp(maxWaitMs, 0, 2_000);
        if (budgetMs == 0)
            return;

        long start = clock.GetTimestamp();
        while (clock.GetElapsedTime(start) < TimeSpan.FromMilliseconds(budgetMs))
        {
            stop.ThrowIfCancellationRequested();
            var window = windows.GetSnapshot();
            var snap = activity.Read(window);
            if (!snap.IsAvailable)
                return;

            long now = clock.GetTimestamp();
            bool pointerQuiet = snap.LastPointerMovementTimestamp is not { } movedAt ||
                clock.GetElapsedTime(movedAt, now) >= TimeSpan.FromMilliseconds(140);
            bool commandQuiet = snap.LastPhysicalCommandTimestamp is not { } cmdAt ||
                clock.GetElapsedTime(cmdAt, now) >= TimeSpan.FromMilliseconds(140);
            if (!snap.IsMouseButtonHeld && pointerQuiet && commandQuiet)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(25), clock, stop).ConfigureAwait(false);
        }
    }

    public Task OpenAsync(CancellationToken stop) =>
        ExecuteAsync(new(AutomationCommandKind.TapAction, GameAction.ToggleMap), stop);

    public Task DragAsync(double dx, double dy, CancellationToken stop) =>
        RetryGestureAsync(() => DragOnceAsync(dx, dy, stop), stop);

    private async Task<bool> DragOnceAsync(double dx, double dy, CancellationToken stop)
    {
        await ExecuteAsync(new(AutomationCommandKind.AcquireLease), stop).ConfigureAwait(false);
        try
        {
            await MoveAsync(0).ConfigureAwait(false);
            await ExecuteAsync(new(AutomationCommandKind.HoldLeft) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            try
            {
                for (int step = 1; step <= 8; step++)
                    await MoveAsync(step / 8d).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(80), clock, stop).ConfigureAwait(false);
            }
            finally
            {
                await TryExecuteAsync(new(AutomationCommandKind.ReleaseLeft, StartsNewWork: false)).ConfigureAwait(false);
            }
        }
        finally
        {
            await ReleaseLeaseSafeAsync().ConfigureAwait(false);
        }

        return true;

        Task MoveAsync(double fraction) => ExecuteAsync(new(AutomationCommandKind.MoveCursor,
            Point: new(.5 + dx * (fraction - .5), .42 + dy * (fraction - .5))) { RequiresExistingLease = true }, stop);
    }

    public Task PanAsync(GameAction action, int holdMs, CancellationToken stop) =>
        ExecuteAsync(new(AutomationCommandKind.HoldAction, action)
        {
            ActionHoldMs = holdMs
        }, stop);

    /// <summary>
    /// Performs a drift-resistant click: hardware absolute move, 5x5 cursor confinement, 1px micro-nudge
    /// to wake Unity's EventSystem pointer, split hover with lease renewal, cursor proximity check,
    /// paired left down/up, and guaranteed confinement release.
    /// </summary>
    public Task ClickAsync(AnchoredRect anchor, System.Drawing.Size client, int hoverMs, CancellationToken stop) =>
        RetryGestureAsync(() => ClickOnceAsync(anchor, client, hoverMs, stop), stop);

    private async Task<bool> ClickOnceAsync(AnchoredRect anchor, System.Drawing.Size client, int hoverMs, CancellationToken stop)
    {
        var pixels = CoordinateMapper.ToClientPixels(anchor, client);
        if (pixels.IsEmpty || client.Width < 2 || client.Height < 2)
            throw new InvalidOperationException("MapClickOutsideClient");
        var point = new ClientPoint((pixels.X + (pixels.Width - 1) / 2d) / (client.Width - 1),
            (pixels.Y + (pixels.Height - 1) / 2d) / (client.Height - 1));
        var nudge = new ClientPoint(Math.Clamp(point.X + 1.0 / (client.Width - 1), 0.0, 1.0), point.Y);

        await WaitForPhysicalMouseReleaseAsync(350, stop).ConfigureAwait(false);

        int effectiveHoverMs = Math.Clamp(hoverMs, 55, 110);
        int halfHoverMs = effectiveHoverMs / 2;
        bool leftHeld = false;

        await ExecuteAsync(new(AutomationCommandKind.AcquireLease), stop).ConfigureAwait(false);
        try
        {
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            await ExecuteAsync(new(AutomationCommandKind.ConfineCursor, Point: point)
            {
                RequiresExistingLease = true,
                ConfineHalfExtentPx = 2
            }, stop).ConfigureAwait(false);
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: nudge) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(20), clock, stop).ConfigureAwait(false);
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(halfHoverMs), clock, stop).ConfigureAwait(false);
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(effectiveHoverMs - halfHoverMs), clock, stop).ConfigureAwait(false);
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);

            await ExecuteAsync(new(AutomationCommandKind.HoldLeft, Point: point)
            {
                RequiresExistingLease = true,
                VerifyCursorTolerancePx = CursorDriftTolerancePx
            }, stop).ConfigureAwait(false);
            leftHeld = true;

            await Task.Delay(TimeSpan.FromMilliseconds(55), clock, CancellationToken.None).ConfigureAwait(false);
            await TryExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }).ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (leftHeld)
                await TryExecuteAsync(new(AutomationCommandKind.ReleaseLeft, StartsNewWork: false)).ConfigureAwait(false);
            await ReleaseLeaseSafeAsync().ConfigureAwait(false);
        }
    }

    public Task<bool> ScrollWheelAsync(ClientPoint point, int detents, CancellationToken stop) =>
        RetryGestureAsync(() => ScrollWheelOnceAsync(point, detents, stop), stop);

    private async Task<bool> ScrollWheelOnceAsync(ClientPoint point, int detents, CancellationToken stop)
    {
        if (detents == 0)
            return false;

        await ExecuteAsync(new(AutomationCommandKind.AcquireLease), stop).ConfigureAwait(false);
        try
        {
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(25), clock, stop).ConfigureAwait(false);
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            return await TryExecuteAsync(new(AutomationCommandKind.ScrollWheel, DeltaY: detents) { RequiresExistingLease = true }).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseLeaseSafeAsync().ConfigureAwait(false);
        }
    }

    public Task ParkCursorAsync(ClientPoint point, CancellationToken stop) =>
        RetryGestureAsync(() => ParkCursorOnceAsync(point, stop), stop);

    private async Task<bool> ParkCursorOnceAsync(ClientPoint point, CancellationToken stop)
    {
        await ExecuteAsync(new(AutomationCommandKind.AcquireLease), stop).ConfigureAwait(false);
        try
        {
            await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
            return true;
        }
        finally
        {
            await ReleaseLeaseSafeAsync().ConfigureAwait(false);
        }
    }

    public AutomationCommand? Poll(AutomationTickContext context, bool hasEvidence)
    {
        if (Volatile.Read(ref _pending) is not { } request || request.Completion.Task.IsCompleted)
            return null;

        if (!request.Submitted)
        {
            if (!hasEvidence && request.Command.Kind is not (AutomationCommandKind.ReleaseLease or AutomationCommandKind.ReleaseLeft or AutomationCommandKind.ReleaseCursorConfinement))
                return null;
            request.Submitted = true;
            return request.Command;
        }

        if (request.StartedAt is { } started)
        {
            if (context.PulseReleasedAt >= started)
            {
                request.Completion.TrySetResult();
                return null;
            }
            if (context.Interruption == GuardStopReason.StaleFrame)
            {
                double elapsedMs = clock.GetElapsedTime(started, context.NowTimestamp).TotalMilliseconds;
                int holdMs = request.Command.ActionHoldMs ?? 0;
                if (elapsedMs < holdMs * 0.5 && request.Retries < 10)
                {
                    request.Retries++;
                    request.StartedAt = null;
                    request.NextRenewMs = 75;
                    request.Submitted = false;
                    return null;
                }
                request.Completion.TrySetResult();
                return null;
            }
        }
        if (context.InputReceipt is { } receipt)
        {
            if (!receipt.Accepted)
            {
                if (receipt.Reason is GuardStopReason.InvalidEvidence or GuardStopReason.StaleFrame &&
                    request.StartedAt is null && request.Retries < 25)
                {
                    request.Retries++;
                    request.Submitted = false;
                    return null;
                }
                if (request.StartedAt is { } startedAt &&
                    receipt.Reason is GuardStopReason.LeaseLost or GuardStopReason.StaleFrame)
                {
                    double elapsedMs = clock.GetElapsedTime(startedAt, context.NowTimestamp).TotalMilliseconds;
                    int holdMs = request.Command.ActionHoldMs ?? 0;
                    if (receipt.Reason == GuardStopReason.LeaseLost && elapsedMs >= Math.Max(0, holdMs - 20))
                    {
                        request.Completion.TrySetResult();
                        return null;
                    }
                    if (receipt.Reason == GuardStopReason.StaleFrame)
                    {
                        if (elapsedMs < holdMs * 0.5 && request.Retries < 10)
                        {
                            request.Retries++;
                            request.StartedAt = null;
                            request.NextRenewMs = 75;
                            request.Submitted = false;
                            return null;
                        }
                        request.Completion.TrySetResult();
                        return null;
                    }
                }
                request.Completion.TrySetException(receipt.Reason == GuardStopReason.LeaseLost && request.Command.RequiresExistingLease
                    ? new LostGestureLease() : new InvalidOperationException("MapInput" + receipt.Reason));
                return null;
            }
            if (request.Command.ActionHoldMs is null)
            {
                request.Completion.TrySetResult();
                return null;
            }
            request.StartedAt ??= receipt.Timestamp;
        }

        if (request.StartedAt is not { } activeStart || !hasEvidence || request.Command.ActionHoldMs is not { } durationMs)
            return null;

        // Only renew leases for holds approaching AutomationHost's 150ms LeaseTTL so short 50-55ms pans
        // never race RenewLease against pulse release or transient static-map stale frames.
        if (durationMs <= 100)
            return null;
        double heldMs = clock.GetElapsedTime(activeStart, context.NowTimestamp).TotalMilliseconds;
        if (heldMs < request.NextRenewMs || durationMs - heldMs <= 25)
            return null;
        request.NextRenewMs = heldMs + 75;
        return new AutomationCommand(AutomationCommandKind.RenewLease, StartsNewWork: false);
    }

    private async Task WaitForPhysicalMouseReleaseAsync(int maxWaitMs, CancellationToken stop)
    {
        if (activity is null || windows is null)
            return;
        long start = clock.GetTimestamp();
        while (clock.GetElapsedTime(start) < TimeSpan.FromMilliseconds(maxWaitMs))
        {
            stop.ThrowIfCancellationRequested();
            var snap = activity.Read(windows.GetSnapshot());
            if (!snap.IsAvailable || !snap.IsMouseButtonHeld)
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(20), clock, stop).ConfigureAwait(false);
        }
    }

    private async Task ReleaseLeaseSafeAsync() =>
        await TryExecuteAsync(new(AutomationCommandKind.ReleaseLease, StartsNewWork: false)).ConfigureAwait(false);

    private async Task<bool> TryExecuteAsync(AutomationCommand command)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await ExecuteAsync(command, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task ExecuteAsync(AutomationCommand command, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var request = new Request(command);
        if (Interlocked.CompareExchange(ref _pending, request, null) is not null)
            throw new InvalidOperationException("MapInputAlreadyPending");
        try { await request.Completion.Task.WaitAsync(stop).ConfigureAwait(false); }
        finally { Interlocked.CompareExchange(ref _pending, null, request); }
    }

    private sealed class Request(AutomationCommand command)
    {
        public AutomationCommand Command { get; } = command;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Submitted;
        public int Retries;
        public long? StartedAt;
        public double NextRenewMs = 75;
    }
}
