using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

/// <summary>Hands off each pan or pointer action to the host and waits for its input receipt.</summary>
public sealed class MapScannerInput(TimeProvider clock)
{
    private Request? _pending;

    public volatile bool Opening = true;
    public bool TogglePending => Volatile.Read(ref _pending)?.Command.Action == GameAction.ToggleMap;

    public Task OpenAsync(CancellationToken stop) =>
        ExecuteAsync(new(AutomationCommandKind.TapAction, GameAction.ToggleMap), stop);

    public async Task DragAsync(double dx, double dy, CancellationToken stop)
    {
        await ExecuteAsync(new(AutomationCommandKind.AcquireLease), stop);
        await MoveAsync(0);
        await ExecuteAsync(new(AutomationCommandKind.HoldLeft) { RequiresExistingLease = true }, stop);
        try
        {
            for (int step = 1; step <= 8; step++)
                await MoveAsync(step / 8d);
            await Task.Delay(TimeSpan.FromMilliseconds(80), clock, stop);
        }
        finally
        {
            await ExecuteAsync(new(AutomationCommandKind.ReleaseLeft, StartsNewWork: false), stop);
        }

        Task MoveAsync(double fraction) => ExecuteAsync(new(AutomationCommandKind.MoveCursor,
            Point: new(.5 + dx * (fraction - .5), .42 + dy * (fraction - .5))) { RequiresExistingLease = true }, stop);
    }

    public Task PanAsync(GameAction action, int holdMs, CancellationToken stop) =>
        ExecuteAsync(new(AutomationCommandKind.HoldAction, action)
        {
            ActionHoldMs = holdMs,
            LeaseRequiresFreshEvidence = true
        }, stop);

    public async Task ClickAsync(AnchoredRect anchor, System.Drawing.Size client, int hoverMs, CancellationToken stop)
    {
        var pixels = CoordinateMapper.ToClientPixels(anchor, client);
        if (pixels.IsEmpty || client.Width < 2 || client.Height < 2)
            throw new InvalidOperationException("MapClickOutsideClient");
        var point = new ClientPoint((pixels.X + (pixels.Width - 1) / 2d) / (client.Width - 1),
            (pixels.Y + (pixels.Height - 1) / 2d) / (client.Height - 1));

        await ExecuteAsync(new(AutomationCommandKind.AcquireLease), stop).ConfigureAwait(false);
        await ExecuteAsync(new(AutomationCommandKind.MoveCursor, Point: point) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(hoverMs), clock, stop).ConfigureAwait(false);
        await ExecuteAsync(new(AutomationCommandKind.LeftClick) { RequiresExistingLease = true }, stop).ConfigureAwait(false);
        await ExecuteAsync(new(AutomationCommandKind.ReleaseLease, StartsNewWork: false), stop).ConfigureAwait(false);
    }

    public AutomationCommand? Poll(AutomationTickContext context, bool hasEvidence)
    {
        if (Volatile.Read(ref _pending) is not { } request || request.Completion.Task.IsCompleted)
            return null;

        if (!request.Submitted)
        {
            if (!hasEvidence && request.Command.Kind is not (AutomationCommandKind.ReleaseLease or AutomationCommandKind.ReleaseLeft))
                return null;
            request.Submitted = true;
            return request.Command;
        }

        if (request.StartedAt is { } started && context.PulseReleasedAt >= started)
        {
            request.Completion.TrySetResult();
            return null;
        }
        if (context.InputReceipt is { } receipt)
        {
            if (!receipt.Accepted)
            {
                // Retry a start superseded by a newer safety observation or brief frame stall.
                if (receipt.Reason is GuardStopReason.InvalidEvidence or GuardStopReason.StaleFrame &&
                    request.StartedAt is null && request.Retries < 25)
                {
                    request.Retries++;
                    request.Submitted = false;
                    return null;
                }
                request.Completion.TrySetException(new InvalidOperationException("MapInput" + receipt.Reason));
                return null;
            }
            if (request.Command.ActionHoldMs is null)
            {
                request.Completion.TrySetResult();
                return null;
            }
            request.StartedAt ??= receipt.Timestamp;
        }

        if (request.StartedAt is null || !hasEvidence)
            return null;
        return new AutomationCommand(AutomationCommandKind.RenewLease, StartsNewWork: false)
        {
            LeaseRequiresFreshEvidence = true
        };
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
    }
}
