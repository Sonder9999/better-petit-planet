using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed class SceneGuard(ICaptureHub capture, IGameWindowMonitor windows, IInputActivityMonitor activity,
    TimeProvider clock) : ISceneGuard
{
    public static TimeSpan NormalMaxAge { get; } = TimeSpan.FromMilliseconds(100);
    public static TimeSpan CriticalMaxAge { get; } = TimeSpan.FromMilliseconds(50);

    internal static bool IsPlayable(PerceptionSnapshot? snapshot) => snapshot is
        { Status: PerceptionFrameStatus.Valid, Scene: { IsValid: true, Value.IsWorldInteractionReady: true } };

    public GuardStopReason CheckEnvironment(in GuardTickContext context)
    {
        if (context.StopToken.IsCancellationRequested)
            return GuardStopReason.Stopped;
        if (context.ManualInputOverride)
            return GuardStopReason.ManualInput;

        var current = windows.GetSnapshot();
        if (!current.CanCapture || capture.State.Status != CaptureStatus.Capturing)
            return GuardStopReason.CaptureUnavailable;
        if (!current.IsForeground)
            return GuardStopReason.FocusLost;
        if (!current.HasSameClientGeometry(context.Window) || capture.CurrentGeneration != context.CaptureGeneration)
            return GuardStopReason.WindowChanged;

        var physical = activity.Read(current);
        if (!physical.IsAvailable)
            return GuardStopReason.CaptureUnavailable;
        if (physical.IsMovementHeld || physical.IsMouseButtonHeld)
            return GuardStopReason.ManualInput;
        long? frameTimestamp = context.Perception?.Frame.CapturedTimestamp;
        long? baseline = context.InputBaselineTimestamp;
        if (frameTimestamp is { } observed && (baseline is null || observed < baseline))
            baseline = observed;
        if (physical.LastPhysicalCommandTimestamp >= baseline || physical.LastPointerMovementTimestamp >= baseline)
            return GuardStopReason.ManualInput;

        return GuardStopReason.None;
    }

    public GuardStopReason CheckFrame(in GuardTickContext context, TimeSpan maxAge)
    {
        var reason = CheckEnvironment(context);
        if (reason != GuardStopReason.None)
            return reason;
        if (context.Perception is not { Status: PerceptionFrameStatus.Valid } perception)
            return GuardStopReason.CaptureUnavailable;

        var frame = perception.Frame;
        if (frame.Generation != context.CaptureGeneration || frame.WindowHandle != context.Window.Handle ||
            frame.ProcessId != context.Window.ProcessId || frame.ClientScreenRect != context.Window.ClientScreenRect ||
            frame.DPIScale != context.Window.DPIScale)
            return GuardStopReason.WindowChanged;

        var age = clock.GetElapsedTime(frame.CapturedTimestamp, clock.GetTimestamp());
        if (age < TimeSpan.Zero || age > maxAge) return GuardStopReason.StaleFrame;
        return perception.Scene is { IsValid: true, Value.State: SceneState.BlockingNotice }
            ? GuardStopReason.SceneBlocked : GuardStopReason.None;
    }

    public static GuardStopReason CheckMapScene(PerceptionSnapshot? snapshot) => snapshot is
        { Status: PerceptionFrameStatus.Valid, Scene: { IsValid: true, Value.State: SceneState.WorldMap } }
        ? GuardStopReason.None : GuardStopReason.SceneBlocked;

    public GuardStopReason CheckMap(in GuardTickContext context, TimeSpan maxAge)
    {
        var reason = CheckFrame(context, maxAge);
        return reason == GuardStopReason.None ? CheckMapScene(context.Perception) : reason;
    }

    public static GuardStopReason CheckInventoryScene(PerceptionSnapshot? snapshot) => snapshot is
        { Status: PerceptionFrameStatus.Valid, Scene: { IsValid: true, Value.State: SceneState.Inventory } }
        ? GuardStopReason.None : GuardStopReason.SceneBlocked;

    public GuardStopReason CheckInventory(in GuardTickContext context, TimeSpan maxAge)
    {
        var reason = CheckFrame(context, maxAge);
        return reason == GuardStopReason.None ? CheckInventoryScene(context.Perception) : reason;
    }

    public GuardStopReason CheckWorld(in GuardTickContext context, TimeSpan maxAge)
    {
        var reason = CheckFrame(context, maxAge);
        if (reason != GuardStopReason.None)
            return reason;
        var scene = context.Perception!.Scene;
        if (!scene.IsValid || scene.Value.State != SceneState.WorldPlayable)
            return GuardStopReason.SceneBlocked;
        return scene.Value.HasTopHUD && scene.Value.HasInventoryEntry
            ? GuardStopReason.None : GuardStopReason.HUDHidden;
    }
}
