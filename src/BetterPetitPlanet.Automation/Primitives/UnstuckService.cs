using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Primitives;

public enum RescueIntent { NorthOnly, ReturnToEntrance, ChainToEntrance }
public readonly record struct RescueResult(RescueText Text, bool Confirmed, bool HUDRestored, GuardStopReason Reason);

public interface IUnstuckService
{
    // Called by an active capture consumer, outside the host dispatch lock.
    Task<RescueResult> UnstuckAsync(RescueIntent intent, CancellationToken stop);
}

public sealed class UnstuckService(ICaptureHub capture, IPerceptionBus perception, IInputArbiter input,
    ISceneGuard guard, IGameWindowMonitor windows, RescueDialogReader reader, TimeProvider clock) : IUnstuckService
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(4);
    private sealed class Interrupted(GuardStopReason reason) : Exception
    {
        public GuardStopReason Reason => reason;
    }

    public async Task<RescueResult> UnstuckAsync(RescueIntent intent, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(intent)) throw new ArgumentOutOfRangeException(nameof(intent));
        var window = windows.GetSnapshot();
        var generation = capture.CurrentGeneration;
        long baseline = clock.GetTimestamp(), sequence = capture.CurrentFrameSeq;
        var observed = RescueText.Unknown;
        bool confirmed = false;
        GuardTickContext evidence = new(null, window, generation, baseline, false, stop)
            { InputBaselineTimestamp = baseline };
        using var lease = input.TryAcquire("unstuck", InputPriority.NormalAction, LeaseDuration, window);
        if (lease is null) return new(observed, false, false, GuardStopReason.InputDenied);

        try
        {
            await WaitWorldAsync(false);
            await TogglePhoneAsync();
            await Delay(900);
            await WaitPhoneAsync(false);
            for (int pass = 0; pass < 2; pass++)
            {
                ClientPoint icon = default;
                bool found = false;
                await WaitAsync(frame =>
                {
                    if (!reader.PhoneVisible(frame)) return false;
                    found = reader.TryFindIcon(frame, out icon);
                    return true;
                });
                if (!found)
                {
                    Send(() => input.MoveCursorNormalized(lease, .260, .570));
                    for (int n = 0; n < 8; n++)
                    {
                        await Delay(63);
                        await WaitPhoneAsync(false);
                        Send(() => input.ScrollWheel(lease, -1));
                    }
                    await Delay(500);
                    await WaitAsync(frame => reader.PhoneVisible(frame) && reader.TryFindIcon(frame, out icon));
                }
                await ClickAsync(icon);
                await Delay(1940);
                var body = await QuestionAsync(false);
                observed = body.Text;
                await ClickAsync(RescueDialogReader.AdvancePoint);
                if (observed == RescueText.Cooling)
                {
                    await ClosePhoneAsync();
                    return new(observed, false, true, GuardStopReason.SceneBlocked);
                }
                await Delay(570);
                var option = await QuestionAsync(true);
                if (option.Text != observed || !option.HasConfirmOption)
                    throw new Interrupted(GuardStopReason.InvalidEvidence);

                bool allowed = observed == RescueText.Nearby
                    ? pass == 0 && intent != RescueIntent.ReturnToEntrance
                    : intent != RescueIntent.NorthOnly;
                if (!allowed)
                {
                    if (!option.HasCancelOption) throw new Interrupted(GuardStopReason.InvalidEvidence);
                    await ClickAsync(RescueDialogReader.CancelPoint);
                    await ClosePhoneAsync();
                    return new(observed, false, true, GuardStopReason.SceneBlocked);
                }

                await ClickAsync(RescueDialogReader.ConfirmPoint);
                confirmed = true;
                if (observed == RescueText.Entrance)
                {
                    // Entrance goes through loading straight to the world. Escape would reopen the phone.
                    await Delay(1200);
                    await WaitWorldAsync(false);
                    return new(observed, true, true, GuardStopReason.None);
                }

                await Delay(500);
                await WaitPhoneAsync(true);
                if (intent == RescueIntent.ChainToEntrance)
                {
                    // Keep the same phone open for the second call.
                    await Delay(500);
                    confirmed = false;
                    continue;
                }
                await ClosePhoneAsync();
                await Delay(1200);
                return new(observed, true, true, GuardStopReason.None);
            }
            throw new Interrupted(GuardStopReason.InvalidEvidence);
        }
        catch (Interrupted error)
        {
            stop.ThrowIfCancellationRequested();
            return new(observed, confirmed, false, error.Reason);
        }

        Task Delay(int ms) => Task.Delay(TimeSpan.FromMilliseconds(ms), clock, stop);

        void Send(Func<bool> dispatch)
        {
            stop.ThrowIfCancellationRequested();
            var reason = guard.CheckFrame(evidence, SceneGuard.NormalMaxAge);
            if (reason != GuardStopReason.None) throw new Interrupted(reason);
            if (!dispatch()) throw new Interrupted(GuardStopReason.InputDenied);
        }

        async Task ClickAsync(ClientPoint point)
        {
            Send(() => input.MoveCursorNormalized(lease, point.X, point.Y));
            await Delay(25);
            Send(() => input.LeftClick(lease));
        }

        async Task TogglePhoneAsync()
        {
            Send(() => input.ActionDown(lease, GameAction.Cancel));
            await Delay(55);
            if (!input.ActionUp(lease, GameAction.Cancel)) throw new Interrupted(GuardStopReason.LeaseLost);
        }

        async Task ClosePhoneAsync()
        {
            await WaitPhoneAsync(false);
            await TogglePhoneAsync();
            await WaitWorldAsync(true);
        }

        async Task WaitWorldAsync(bool retryClose)
        {
            int hits = 0, retries = 0;
            long lastEscape = clock.GetTimestamp();
            while (true)
            {
                await WaitAsync(frame =>
                {
                    if (guard.CheckWorld(evidence, SceneGuard.NormalMaxAge) == GuardStopReason.None)
                        return ++hits >= 2;
                    hits = 0;
                    return retryClose && retries < 2 && clock.GetElapsedTime(lastEscape).TotalMilliseconds >= 2500
                        && reader.PhoneVisible(frame);
                }, 25000);
                if (hits >= 2) return;
                await TogglePhoneAsync();
                lastEscape = clock.GetTimestamp();
                retries++;
            }
        }

        async Task WaitPhoneAsync(bool advanceRescue)
        {
            for (int step = 0; step <= 3; step++)
            {
                bool phone = false;
                await WaitAsync(frame =>
                {
                    phone = reader.PhoneVisible(frame);
                    return phone || advanceRescue && reader.Read(frame, false).Text is RescueText.Arriving or RescueText.Success;
                }, advanceRescue ? 25000 : 12000);
                if (phone) return;
                if (step == 3) throw new Interrupted(GuardStopReason.Timeout);
                await ClickAsync(RescueDialogReader.AdvancePoint);
                await Delay(1400);
            }
        }

        async Task<RescueDialogObservation> QuestionAsync(bool options)
        {
            RescueDialogObservation? result = null;
            await WaitAsync(frame =>
            {
                result = reader.Read(frame, options);
                if (result.OptionConflict) throw new Interrupted(GuardStopReason.InvalidEvidence);
                return result.Text is RescueText.Nearby or RescueText.Entrance or RescueText.Cooling &&
                    (!options || result.HasConfirmOption);
            });
            return result!;
        }

        async Task WaitAsync(Func<CaptureFrameRef, bool> match, int timeout = 12000)
        {
            long start = clock.GetTimestamp();
            while (clock.GetElapsedTime(start).TotalMilliseconds < timeout)
            {
                stop.ThrowIfCancellationRequested();
                if (!input.TryRenew(lease, LeaseDuration)) throw new Interrupted(GuardStopReason.LeaseLost);
                using (var frame = capture.TryAcquireLatestFrame(sequence))
                {
                    if (frame is not null && frame.Info.CapturedTimestamp >= start)
                    {
                        sequence = frame.Info.FrameSeq;
                        var snapshot = await perception.GetSnapshotAsync(frame, PerceptionMask.Scene, stop).ConfigureAwait(false);
                        if (snapshot.Frame != frame.Info) throw new Interrupted(GuardStopReason.InvalidEvidence);
                        evidence = evidence with { Perception = snapshot, NowTimestamp = clock.GetTimestamp() };
                        var reason = guard.CheckFrame(evidence, SceneGuard.NormalMaxAge);
                        if (reason == GuardStopReason.None && match(frame) &&
                            guard.CheckFrame(evidence, SceneGuard.NormalMaxAge) == GuardStopReason.None) return;
                        if (reason is not (GuardStopReason.None or GuardStopReason.StaleFrame))
                            throw new Interrupted(reason);
                    }
                }
                await Delay(40);
            }
            throw new Interrupted(GuardStopReason.Timeout);
        }
    }
}
