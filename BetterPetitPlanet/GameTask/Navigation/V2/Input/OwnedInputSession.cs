using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Input;

public interface INavInput
{
    InputMode Mode { get; set; }
    NormalizedViewport Viewport { get; }
    ScreenMetricProfile Profile { get; }
    ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct);
    Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct);
    Task ClickAsync(Uv target, CancellationToken ct);
    Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct);
    Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct);
    Task ReleaseAsync();
    bool IsPausedForFocus => false;
    Task WaitForFocusAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed record InputGuardCheck(bool Allowed, string? Reason = null, NormalizedViewport? Viewport = null);

public sealed record InputSessionOptions(
    Guid RunId,
    InputWindowIdentity Window,
    NormalizedViewport Viewport,
    ScreenMetricProfile Profile,
    InputOwnershipRegistry Registry,
    INativeInputTransport Transport,
    EmergencyStop EmergencyStop,
    Func<Guid, InputWindowIdentity, NormalizedViewport, InputMode, InputGuardCheck> Guard,
    Func<long>? MonotonicMs = null,
    Func<TimeSpan, CancellationToken, Task>? DelayAsync = null,
    int ReleaseAttempts = 5,
    int ReleaseIntervalMs = 10,
    int DefaultReleaseBudgetMs = 2000,
    Func<bool>? FocusCheck = null,
    int FocusResumeStableMs = 450);

public sealed class OwnedInputSession : INavInput, IAsyncDisposable
{
    private readonly record struct ActiveLease(long LeaseId, OwnedKeyCommand Command);

    private static readonly (KeyMask Bit, ushort Scan, ushort Vk, string Device)[] KeyTable =
    [
        (KeyMask.W, 0x11, 0x57, "keyboard"), (KeyMask.A, 0x1E, 0x41, "keyboard"),
        (KeyMask.S, 0x1F, 0x53, "keyboard"), (KeyMask.D, 0x20, 0x44, "keyboard"),
        (KeyMask.Shift, 0x2A, 0xA0, "keyboard"), (KeyMask.Ctrl, 0x1D, 0xA2, "keyboard"),
        (KeyMask.Space, 0x39, 0x20, "keyboard"), (KeyMask.Tab, 0x0F, 0x09, "keyboard"),
        (KeyMask.F, 0x21, 0x46, "keyboard"), (KeyMask.Z, 0x2C, 0x5A, "keyboard"),
        (KeyMask.M, 0x32, 0x4D, "keyboard"), (KeyMask.Esc, 0x01, 0x1B, "keyboard"),
        (KeyMask.LeftMouse, 0, 1, "mouse"), (KeyMask.RightMouse, 0, 2, "mouse")
    ];

    private readonly InputSessionOptions _options;
    private readonly InputOwner _owner;
    private readonly InputRoute _keyboardRoute;
    private readonly InputRoute _mouseRoute;
    private readonly Func<long> _clockMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<ActiveLease> _leases = [];
    private readonly object _releaseSync = new();
    private Task? _releaseTask;
    private long _stopDeadlineMs = long.MaxValue;
    private volatile int _mode;
    private volatile bool _focusPaused;

    public Guid RunId => _options.RunId;
    public NormalizedViewport Viewport => _options.Viewport;
    public ScreenMetricProfile Profile => _options.Profile;
    public InputMode Mode { get => (InputMode)_mode; set => _mode = (int)value; }
    public Task Completion => _completion.Task;
    public bool ReleaseFault { get; private set; }
    public bool IsStopped => _stop.IsCancellationRequested;
    public bool IsPausedForFocus => _focusPaused || (_options.FocusCheck is { } check && !check());
    public string? StopReason { get; private set; }

    public int OwnedKeysCount => _options.Registry.CapturePublishedSnapshot().Leases
        .Count(l => ReferenceEquals(l.Owner, _owner) && l.Device == "keyboard");
    public int OwnedButtonsCount => _options.Registry.CapturePublishedSnapshot().Leases
        .Count(l => ReferenceEquals(l.Owner, _owner) && l.Device == "mouse");
    public int InFlightCount => _options.Registry.CapturePublishedSnapshot().InFlight
        .Count(f => ReferenceEquals(f.Owner, _owner));

    public OwnedInputSession(InputSessionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.RunId == Guid.Empty) throw new ArgumentException("RunId cannot be empty.", nameof(options));
        if (!options.Viewport.IsValid) throw new ArgumentException("Viewport is invalid.", nameof(options));
        ArgumentNullException.ThrowIfNull(options.Window);
        ArgumentNullException.ThrowIfNull(options.Profile);
        ArgumentNullException.ThrowIfNull(options.Registry);
        ArgumentNullException.ThrowIfNull(options.Transport);
        ArgumentNullException.ThrowIfNull(options.EmergencyStop);
        ArgumentNullException.ThrowIfNull(options.Guard);

        _clockMs = options.MonotonicMs ?? (() => Environment.TickCount64);
        _delayAsync = options.DelayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
        _owner = new InputOwner($"NavV2:{options.RunId:N}");
        _keyboardRoute = new InputRoute("nav-v2-keyboard", options.Window);
        _mouseRoute = new InputRoute("nav-v2-mouse", options.Window);

        options.EmergencyStop.Attach(this);
        try
        {
            options.Registry.AcquireExclusive(_owner);
            options.Registry.ConfigureReleasePolicy(_owner, Math.Max(1, options.ReleaseAttempts), Math.Max(1, options.ReleaseIntervalMs));
        }
        catch
        {
            options.EmergencyStop.Detach(this);
            throw;
        }
    }

    public void RequestStop(long? deadlineMs = null)
    {
        _owner.CloseAdmission();
        if (deadlineMs is long deadline)
        {
            long current;
            do { current = Volatile.Read(ref _stopDeadlineMs); if (current <= deadline) break; }
            while (Interlocked.CompareExchange(ref _stopDeadlineMs, deadline, current) != current);
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _ = ReleaseAsync();
    }

    public async Task WaitForFocusAsync(CancellationToken ct)
    {
        var check = _options.FocusCheck;
        if (check is null) return;
        if (check() && !_focusPaused) return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        bool logged = false;
        if (!_focusPaused)
        {
            _focusPaused = true;
            logged = true;
            Serilog.Log.Information("[NavFocus] Game lost foreground; paused and releasing active inputs (waiting for focus return)");
        }

        // Release any currently held leases immediately without closing input admission.
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_leases.Count > 0)
                await ReleaseLeasesUnlockedAsync(_leases.ToArray()).ConfigureAwait(false);
        }
        finally { _gate.Release(); }

        long? stableSinceMs = null;
        int stableRequiredMs = Math.Max(0, _options.FocusResumeStableMs);
        while (true)
        {
            linked.Token.ThrowIfCancellationRequested();
            if (check())
            {
                long now = _clockMs();
                stableSinceMs ??= now;
                if (now - stableSinceMs.Value >= stableRequiredMs)
                {
                    _focusPaused = false;
                    if (logged)
                        Serilog.Log.Information("[NavFocus] Game foreground restored cleanly; resuming");
                    return;
                }
            }
            else
            {
                stableSinceMs = null;
            }
            await _delayAsync(TimeSpan.FromMilliseconds(60), linked.Token).ConfigureAwait(false);
        }
    }

    public async ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct)
    {
        var commands = BuildCommands(keys, isDown: true);
        if (commands.Count == 0) throw new ArgumentException("No valid keys specified.", nameof(keys));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        if (_options.FocusCheck is not null)
            await WaitForFocusAsync(linked.Token).ConfigureAwait(false);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            EnsureAdmitted(linked.Token);
            var acquired = new List<ActiveLease>(commands.Count);
            var keyCommands = commands.Where(c => c.Device == "keyboard").ToArray();
            var mouseCommands = commands.Where(c => c.Device == "mouse").ToArray();

            if (keyCommands.Length > 0 && !SubmitDownBatch(keyCommands, _options.Transport.SendKeys, _keyboardRoute, acquired, out string? error))
            {
                await ReleaseLeasesUnlockedAsync(acquired).ConfigureAwait(false);
                throw new InvalidOperationException(error);
            }
            if (mouseCommands.Length > 0 && !SubmitDownBatch(mouseCommands, _options.Transport.SendButtons, _mouseRoute, acquired, out string? mouseError))
            {
                await ReleaseLeasesUnlockedAsync(acquired).ConfigureAwait(false);
                throw new InvalidOperationException(mouseError);
            }

            _leases.AddRange(acquired);
            return new KeyLease(this, acquired.ToImmutableArray());
        }
        catch
        {
            if (_stop.IsCancellationRequested) _ = ReleaseAsync();
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
    {
        if (duration < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        if (_options.FocusCheck is not null)
            await WaitForFocusAsync(linked.Token).ConfigureAwait(false);
        await using var lease = await PressAsync(keys, ct).ConfigureAwait(false);
        if (duration > TimeSpan.Zero)
        {
            if (_options.FocusCheck is { } check)
            {
                long endMs = _clockMs() + (long)Math.Ceiling(duration.TotalMilliseconds);
                while (true)
                {
                    long rem = endMs - _clockMs();
                    if (rem <= 0) break;
                    if (!check())
                    {
                        await lease.DisposeAsync().ConfigureAwait(false);
                        await WaitForFocusAsync(linked.Token).ConfigureAwait(false);
                        return;
                    }
                    await _delayAsync(TimeSpan.FromMilliseconds(Math.Min(40, rem)), linked.Token).ConfigureAwait(false);
                }
            }
            else
            {
                await _delayAsync(duration, linked.Token).ConfigureAwait(false);
            }
        }
        EnsureAdmitted(linked.Token);
    }

    public async Task ClickAsync(Uv target, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        if (_options.FocusCheck is not null)
            await WaitForFocusAsync(linked.Token).ConfigureAwait(false);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        var acquired = new List<ActiveLease>(1);
        try
        {
            EnsureAdmitted(linked.Token);
            PositionAndVerifyCursor(target);

            var down = new[] { new OwnedKeyCommand(0, 1, IsDown: true, Device: "mouse") };
            if (!SubmitDownBatch(down, _options.Transport.SendButtons, _mouseRoute, acquired, out string? error))
            {
                await ReleaseLeasesUnlockedAsync(acquired).ConfigureAwait(false);
                throw new InvalidOperationException(error);
            }
            _leases.AddRange(acquired);
            try
            {
                await _delayAsync(TimeSpan.FromMilliseconds(Math.Max(0, Profile.ClickHoldMs)), linked.Token).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseLeasesUnlockedAsync(acquired).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct)
    {
        if (detents == 0) return;
        if (spacing < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(spacing));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        if (_options.FocusCheck is not null)
            await WaitForFocusAsync(linked.Token).ConfigureAwait(false);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            EnsureAdmitted(linked.Token);
            PositionAndVerifyCursor(target);

            int count = Math.Abs(detents);
            int step = Math.Sign(detents);
            for (int i = 0; i < count; i++)
            {
                EnsureAdmitted(linked.Token);
                var sub = _options.Registry.SubmitTransient(_owner, _mouseRoute, () => _options.Transport.SendMotion(0, 0, step));
                if (sub.SubmittedCount != 1)
                    throw new InvalidOperationException($"ScrollSubmitFailed:{sub.ErrorCode}");
                if (i + 1 < count && spacing > TimeSpan.Zero)
                    await _delayAsync(spacing, linked.Token).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct)
    {
        if (!double.IsFinite(dxWidths) || !double.IsFinite(dyHeights))
            throw new ArgumentOutOfRangeException(nameof(dxWidths));

        int dx = (int)Math.Round(dxWidths * Viewport.Width);
        int dy = (int)Math.Round(dyHeights * Viewport.Height);
        if (dx == 0 && dy == 0) return 0;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        if (_options.FocusCheck is not null)
            await WaitForFocusAsync(linked.Token).ConfigureAwait(false);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            EnsureAdmitted(linked.Token);
            var sub = _options.Registry.SubmitTransient(_owner, _mouseRoute, () => _options.Transport.SendMotion(dx, dy, 0));
            return sub.SubmittedCount == 1 ? (Math.Abs(dx) >= Math.Abs(dy) ? dx : dy) : 0;
        }
        finally { _gate.Release(); }
    }

    public Task ReleaseAsync()
    {
        lock (_releaseSync)
        {
            _releaseTask ??= DrainAsync();
            return _releaseTask;
        }
    }

    public ValueTask DisposeAsync() => new(ReleaseAsync());

    private async Task DrainAsync()
    {
        _owner.CloseAdmission();
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }

        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            long deadline = ComputeCleanupDeadline();
            if (_leases.Count > 0)
                await ReleaseLeasesUnlockedAsync(_leases.ToArray(), deadline).ConfigureAwait(false);

            var remaining = _options.Registry.CapturePublishedSnapshot().Leases
                .Where(l => ReferenceEquals(l.Owner, _owner))
                .Select(l => new ActiveLease(l.LeaseId, new OwnedKeyCommand(l.Scancode, l.Vk, false, l.Extended, l.LeaseId, l.Device)))
                .ToArray();
            if (remaining.Length > 0)
                await ReleaseLeasesUnlockedAsync(remaining, deadline).ConfigureAwait(false);

            foreach (var r in _options.Registry.CapturePublishedSnapshot().CompletedReceipts
                .Where(r => ReferenceEquals(r.Owner, _owner)).ToArray())
                _options.Registry.AcknowledgeReceipt(_owner, r.LeaseId);

            var finalSnap = _options.Registry.CapturePublishedSnapshot();
            bool clean = !finalSnap.Leases.Any(l => ReferenceEquals(l.Owner, _owner)) &&
                         !finalSnap.InFlight.Any(f => ReferenceEquals(f.Owner, _owner)) &&
                         !finalSnap.CompletedReceipts.Any(r => ReferenceEquals(r.Owner, _owner));
            if (!clean) ReleaseFault = true;
            else
            {
                try { _options.Registry.EndExclusive(_owner); _options.EmergencyStop.Detach(this); }
                catch { ReleaseFault = true; }
            }
        }
        catch { ReleaseFault = true; }
        finally { _gate.Release(); _completion.TrySetResult(); }
    }

    private async Task ReleaseSingleLeaseGroupAsync(ImmutableArray<ActiveLease> group)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { await ReleaseLeasesUnlockedAsync(group).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task ReleaseLeasesUnlockedAsync(IReadOnlyList<ActiveLease> group, long? deadlineOverride = null)
    {
        if (group.Count == 0) return;
        long deadline = deadlineOverride ?? ComputeCleanupDeadline();
        var activeIds = _options.Registry.CapturePublishedSnapshot().Leases
            .Where(l => ReferenceEquals(l.Owner, _owner)).Select(l => l.LeaseId).ToHashSet();
        var pending = group.Where(l => activeIds.Contains(l.LeaseId)).Reverse().ToList();
        if (pending.Count == 0)
        {
            foreach (var l in group) _leases.RemoveAll(x => x.LeaseId == l.LeaseId);
            return;
        }

        // Release contiguous same-device ups in one reverse-order batch.
        while (pending.Count > 0)
        {
            string device = pending[0].Command.Device;
            var batch = new List<ActiveLease> { pending[0] };
            for (int i = 1; i < pending.Count && pending[i].Command.Device == device; i++)
                batch.Add(pending[i]);
            await SubmitUpBatchWithRetriesAsync(batch, device, deadline).ConfigureAwait(false);
            pending.RemoveRange(0, batch.Count);
        }
    }

    private async Task SubmitUpBatchWithRetriesAsync(List<ActiveLease> batch, string device, long deadline)
    {
        var sender = device == "mouse"
            ? (Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission>)_options.Transport.SendButtons
            : _options.Transport.SendKeys;
        var route = device == "mouse" ? _mouseRoute : _keyboardRoute;
        var remaining = new List<ActiveLease>(batch);

        for (int attempt = 0; attempt < Math.Max(1, _options.ReleaseAttempts) + 2 && remaining.Count > 0; attempt++)
        {
            var upCommands = remaining.Select(l => l.Command with { IsDown = false, LeaseId = l.LeaseId }).ToArray();
            var sub = _options.Registry.Submit(
                _owner, upCommands, sender, (_, _, _) => false, affectsPhysicalKeyState: true, route: route,
                observationProvider: (s, v, ext, epoch) => _options.Transport.Observe(new(s, v, false, ext, Device: device), epoch),
                deadlineMs: deadline);

            if (sub.Receipts is not null)
            {
                foreach (var receipt in sub.Receipts.Where(r => r.Completed))
                {
                    _options.Registry.AcknowledgeReceipt(_owner, receipt.LeaseId);
                    remaining.RemoveAll(l => l.LeaseId == receipt.LeaseId);
                    _leases.RemoveAll(l => l.LeaseId == receipt.LeaseId);
                }
            }

            if (remaining.Count == 0 || _clockMs() >= deadline) break;
            var snap = _options.Registry.CapturePublishedSnapshot();
            bool retryable = remaining.Any(r => snap.Leases.Any(l =>
                l.LeaseId == r.LeaseId &&
                l.Status is InputLeaseStatus.Held or InputLeaseStatus.Failed or InputLeaseStatus.RetryWaiting or InputLeaseStatus.DeferredHeld or InputLeaseStatus.DeferredUnknown));
            if (!retryable) break;

            long waitMs = Math.Min(Math.Max(1, _options.ReleaseIntervalMs), Math.Max(1, deadline - _clockMs()));
            await _delayAsync(TimeSpan.FromMilliseconds(waitMs), CancellationToken.None).ConfigureAwait(false);
        }

        if (remaining.Count > 0) ReleaseFault = true;
    }

    private bool SubmitDownBatch(
        OwnedKeyCommand[] commands, Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender,
        InputRoute route, List<ActiveLease> acquired, out string? error)
    {
        string device = commands[0].Device;
        var sub = _options.Registry.Submit(
            _owner, commands, sender, (_, _, _) => false, affectsPhysicalKeyState: true, route: route,
            observationProvider: (s, v, ext, epoch) => _options.Transport.Observe(new(s, v, true, ext, Device: device), epoch));

        if (sub.Receipts is not null)
        {
            for (int i = 0; i < sub.SubmittedCount && i < sub.Receipts.Count; i++)
            {
                var r = sub.Receipts[i];
                if (r.Status == InputLeaseStatus.NativeDownSubmitted)
                    acquired.Add(new ActiveLease(r.LeaseId, commands[i] with { LeaseId = r.LeaseId }));
            }
        }

        if (sub.SubmittedCount == commands.Length) { error = null; return true; }
        var failedStatus = sub.Receipts?.LastOrDefault()?.Status ?? InputLeaseStatus.Failed;
        error = $"SubmitDownIncomplete:{sub.SubmittedCount}/{commands.Length}:{failedStatus}:{sub.ErrorCode}";
        return false;
    }

    private void PositionAndVerifyCursor(Uv target)
    {
        var screen = Viewport.ToScreen(target);
        if (!_options.Transport.Position(screen))
            throw new InvalidOperationException("CursorPositionFailed");
        var actual = _options.Transport.ReadCursor();
        if (!Viewport.MatchesCursor(target, actual, Profile.CursorTolerance))
            throw new InvalidOperationException($"CursorMismatch:expected=({screen.X},{screen.Y}),actual=({actual.X},{actual.Y})");
    }

    private void EnsureAdmitted(CancellationToken ct)
    {
        if (ReleaseFault) throw new InvalidOperationException("ReleaseFault");
        ct.ThrowIfCancellationRequested();
        if (_owner.IsClosing || _options.Registry.IsClosing)
            throw new OperationCanceledException("InputAdmissionClosed");

        var check = _options.Guard(_options.RunId, _options.Window, _options.Viewport, Mode);
        if (!check.Allowed)
        {
            StopReason = check.Reason ?? "GuardRejected";
            RequestStop();
            throw new OperationCanceledException(StopReason);
        }
        if (check.Viewport is { } live && (live.Width != Viewport.Width || live.Height != Viewport.Height ||
            live.Dpi != Viewport.Dpi || live.Revision != Viewport.Revision || live.ScreenX != Viewport.ScreenX || live.ScreenY != Viewport.ScreenY))
        {
            StopReason = "ViewportChanged";
            RequestStop();
            throw new OperationCanceledException(StopReason);
        }
    }

    private long ComputeCleanupDeadline()
    {
        long configured = Volatile.Read(ref _stopDeadlineMs);
        long local = _clockMs() + Math.Max(50, _options.DefaultReleaseBudgetMs);
        return configured < local ? configured : local;
    }

    private static List<OwnedKeyCommand> BuildCommands(KeyMask keys, bool isDown)
    {
        if (keys == KeyMask.None) return [];
        if (keys.HasFlag(KeyMask.W | KeyMask.S) || keys.HasFlag(KeyMask.A | KeyMask.D) || keys.HasFlag(KeyMask.Shift | KeyMask.Ctrl))
            throw new ArgumentException($"Conflicting key combination: {keys}", nameof(keys));

        var list = new List<OwnedKeyCommand>(4);
        foreach (var (bit, scan, vk, device) in KeyTable)
            if (keys.HasFlag(bit)) list.Add(new OwnedKeyCommand(scan, vk, isDown, Extended: false, LeaseId: 0, Device: device));
        return list;
    }

    private sealed class KeyLease(OwnedInputSession session, ImmutableArray<ActiveLease> leases) : IAsyncDisposable
    {
        private int _disposed;
        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) != 0 ? ValueTask.CompletedTask : new ValueTask(session.ReleaseSingleLeaseGroupAsync(leases));
    }
}
