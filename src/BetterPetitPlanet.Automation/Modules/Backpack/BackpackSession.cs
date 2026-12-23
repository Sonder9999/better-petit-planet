using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public interface IBackpackSession
{
    Mat Capture(CancellationToken token);
    Task OpenAsync(CancellationToken token);
    Task ClickAsync(Point2d point, CancellationToken token);
    Task ScrollAsync(int ticks, CancellationToken token);
    Task WaitAsync(int milliseconds, CancellationToken token) => Task.Delay(milliseconds, token);
}

public sealed class BackpackScanService(ICaptureHub capture, IGameWindowMonitor windows, IInputArbiter input,
    IAutomationHost host, AppPathResolver paths, BackpackTextRecognizer ocr, TimeProvider clock,
    IPerceptionBus perception, ISceneGuard scene, ISceneTransitionService transition, IConfigService config)
{
    private const string Consumer = "backpack-scanner";
    private int _running;

    public async Task<BackpackResult> RunAsync(BackpackScanOptions options, BackpackResult? previous,
        IProgress<BackpackScanProgress> progress, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("BackpackBusy");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop);
        void Emergency(object? sender, EventArgs args) => linked.Cancel();
        input.EmergencyStopTriggered += Emergency;
        try
        {
            var token = linked.Token;
            options.Validate();
            token.ThrowIfCancellationRequested();
            if (host.GetStatuses().Any(s => s.IsActive) || transition.IsActive)
                throw new InvalidOperationException("BackpackBusy");
            long start = clock.GetTimestamp();
            var target = windows.GetSnapshot();
            while (!target.AcceptsInput)
            {
                if (clock.GetElapsedTime(start) > TimeSpan.FromMilliseconds(2500))
                    throw new TimeoutException("BackpackFocus");
                token.ThrowIfCancellationRequested();
                if (target.HasWindow) WindowActivator.TryActivate(target.Handle);
                await Task.Delay(80, token);
                target = windows.GetSnapshot();
            }
            await Task.Delay(150, token);
            target = windows.GetSnapshot();
            capture.AcquireSession(Consumer);
            try
            {
                var session = new BackpackSession(capture, windows, target, input, host, clock,
                    perception, scene, transition);
                var scanner = new BackpackScanner(session, new BackpackCatalog(paths), ocr, paths,
                    DiagnosticPolicy.ArtifactsEnabled(config.Config.General));
                return previous is null
                    ? await scanner.ScanAsync(options, progress, token)
                    : await scanner.ResolveUncertainAsync(previous, options, progress, token);
            }
            finally { await capture.ReleaseSessionAsync(Consumer); }
        }
        finally
        {
            input.EmergencyStopTriggered -= Emergency;
            Volatile.Write(ref _running, 0);
        }
    }
}

internal sealed class BackpackSession(ICaptureHub capture, IGameWindowMonitor windows, GameWindowSnapshot target,
    IInputArbiter input, IAutomationHost host, TimeProvider clock,
    IPerceptionBus perception, ISceneGuard scene, ISceneTransitionService transition) : IBackpackSession
{
    private readonly long _baseline = clock.GetTimestamp();
    private long? _generation;
    private long _lastSequence;
    private long _afterInput;

    private void Guard(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = windows.GetSnapshot();
        if (!current.AcceptsInput || !target.HasSameClientGeometry(current))
            throw new InvalidOperationException("BackpackFocus");
        if (_generation is { } expected && capture.CurrentGeneration != expected)
        {
            // WGC fences a publication after its short freshness window. If the
            // same game window is still focused and no input release is pending,
            // the next frame is a safe continuation of this backpack session.
            // Keep rejecting changes while a key or button might still be held.
            if (capture.State.Status != CaptureStatus.Capturing || input.PendingReleaseCount != 0)
                throw new InvalidOperationException("BackpackFocus");
            _generation = capture.CurrentGeneration;
            _lastSequence = 0;
        }
        if (_generation.HasValue)
        {
            var reason = scene.CheckEnvironment(Context(null, token));
            if (reason == GuardStopReason.ManualInput) throw new OperationCanceledException("BackpackManualInput", token);
            if (reason != GuardStopReason.None) throw new InvalidOperationException($"BackpackInput: {reason}");
        }
        if (host.GetStatuses().Any(status => status.IsActive))
            throw new InvalidOperationException("BackpackBusy");
    }

    public async Task WaitAsync(int milliseconds, CancellationToken token)
    {
        long start = clock.GetTimestamp();
        int remaining = milliseconds;
        while (remaining > 0)
        {
            await Task.Delay(Math.Min(remaining, 25), token);
            Guard(token);
            remaining = milliseconds - (int)clock.GetElapsedTime(start).TotalMilliseconds;
        }
    }

    public Mat Capture(CancellationToken token)
    {
        long start = clock.GetTimestamp();
        while (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(3))
        {
            Guard(token);
            using var frame = capture.TryAcquireLatestFrame(_lastSequence);
            if (frame is { Info: var info } && info.Generation == capture.CurrentGeneration &&
                (_generation.HasValue || clock.GetElapsedTime(info.CapturedTimestamp) < TimeSpan.FromSeconds(1)) &&
                info.CapturedTimestamp >= _afterInput && info.WindowHandle == target.Handle &&
                info.ProcessId == target.ProcessId && info.ClientScreenRect == target.ClientScreenRect &&
                info.DPIScale == target.DPIScale && frame.CaptureFullFrame() is { } pixels)
            {
                _generation ??= info.Generation;
                _lastSequence = info.FrameSeq;
                return CapturedPixels.ToBGR(pixels);
            }
            token.WaitHandle.WaitOne(5);
        }
        throw new TimeoutException("BackpackCapture");
    }

    private InputLease Acquire(CancellationToken token)
    {
        Guard(token);
        return input.TryAcquire("backpack", InputPriority.NormalAction, TimeSpan.FromSeconds(1), target)
            ?? throw new InvalidOperationException("BackpackBusy");
    }

    private static void Require(bool accepted)
    {
        if (!accepted) throw new IOException("BackpackInput");
    }

    private GuardTickContext Context(PerceptionSnapshot? snapshot, CancellationToken token) =>
        new(snapshot, target, _generation ?? capture.CurrentGeneration, clock.GetTimestamp(), false, token)
        { InputBaselineTimestamp = _baseline };

    public async Task OpenAsync(CancellationToken token)
    {
        var id = Guid.NewGuid();
        var request = new SceneTransitionRequest(id, new("backpack", id), SceneTransitionTarget.Inventory);
        long start = clock.GetTimestamp(), seq = 0;
        bool started = false;
        try
        {
            while (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(8))
            {
                Guard(token);
                var snapshot = await perception.GetLatestSnapshotAsync(seq,
                    PerceptionMask.Scene | PerceptionMask.ToolWheel | PerceptionMask.Dialog, token);
                if (snapshot != null)
                {
                    seq = snapshot.FrameSeq;
                    var context = Context(snapshot, token);
                    var reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
                    if (reason == GuardStopReason.ManualInput)
                        throw new OperationCanceledException("BackpackManualInput", token);
                    if (snapshot.Scene.IsValid && reason == GuardStopReason.None)
                    {
                        _generation ??= context.CaptureGeneration;
                        var status = started ? transition.Tick(context) : transition.TryStart(request, context);
                        started = status.State == GuardOperationState.Active;
                        if (status.State == GuardOperationState.Succeeded &&
                            scene.CheckInventory(context, SceneGuard.NormalMaxAge) == GuardStopReason.None)
                        {
                            _lastSequence = seq;
                            return;
                        }
                        if (!started)
                        {
                            if (status.StopReason is GuardStopReason.StaleFrame or GuardStopReason.HUDHidden or GuardStopReason.InputDenied)
                            {
                                await Task.Delay(60, token);
                                continue;
                            }
                            throw new InvalidOperationException("BackpackScene",
                                new InvalidOperationException(status.StopReason.ToString()));
                        }
                    }
                }
                await Task.Delay(12, token);
            }
            throw new TimeoutException("BackpackScene");
        }
        finally
        {
            if (started) transition.Cancel(id, GuardStopReason.Stopped);
        }
    }

    private async Task VerifyInventoryAsync(CancellationToken token)
    {
        long start = clock.GetTimestamp();
        while (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(1))
        {
            Guard(token);
            var snapshot = await perception.GetLatestSnapshotAsync(0, PerceptionMask.Scene, token);
            if (snapshot != null && scene.CheckInventory(Context(snapshot, token), SceneGuard.NormalMaxAge) == GuardStopReason.None)
                return;
            await Task.Delay(15, token);
        }
        throw new InvalidOperationException("BackpackScene");
    }

    public async Task ClickAsync(Point2d point, CancellationToken token)
    {
        await VerifyInventoryAsync(token);
        using var lease = Acquire(token);
        Require(input.MoveCursorNormalized(lease, point.X, point.Y));
        await WaitAsync(65, token);
        Require(input.LeftDown(lease));
        await WaitAsync(65, token);
        Require(input.LeftUp(lease));
        await WaitAsync(40, token);
        Require(input.MoveCursorNormalized(lease, .934, .785));
        _afterInput = clock.GetTimestamp();
    }

    public async Task ScrollAsync(int ticks, CancellationToken token)
    {
        await VerifyInventoryAsync(token);
        using var lease = Acquire(token);
        Require(input.MoveCursorNormalized(lease, .80, .5));
        await Task.Delay(30, token);
        Guard(token);
        Require(input.ScrollWheel(lease, ticks));
        _afterInput = clock.GetTimestamp();
        Require(input.MoveCursorNormalized(lease, .934, .785));
    }
}
