using System.Diagnostics;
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
    private static readonly TimeSpan StaticFrameDelay = TimeSpan.FromMilliseconds(160);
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
        var lines = new RescueDialogReader.LineCache();
        bool confirmed = false;
        GuardTickContext evidence = new(null, window, generation, baseline, false, stop)
            { InputBaselineTimestamp = baseline };
        // A cold DirectML session can outlast the entire lease. Fail before opening
        // the phone if rescue text cannot be read. Keep the original input baseline.
        if (!await Task.Run(reader.Prepare, stop).ConfigureAwait(false))
            return new(observed, false, false, GuardStopReason.InvalidEvidence);
        stop.ThrowIfCancellationRequested();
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
                lines.Clear();
                ClientPoint icon = default;
                ClientPoint? stableIcon = null;
                NormalizedRect? lastPhoneBar = null;
                double bestScore = -1;
                ClientPoint bestPoint = default;
                int scrollSteps = 0;
                long searchStart = clock.GetTimestamp();
                bool positioned = false;
                while (true)
                {
                    int remaining = 12_000 - (int)clock.GetElapsedTime(searchStart).TotalMilliseconds;
                    if (remaining <= 0)
                    {
                        Trace.TraceWarning(
                            "UnstuckIconSearchTimeout Pass={0} ScrollSteps={1} BestScore={2:F3} BestPos=({3:F3},{4:F3})",
                            pass, scrollSteps, bestScore, bestPoint.X, bestPoint.Y);
                        throw new Interrupted(GuardStopReason.Timeout);
                    }
                    bool found = false;
                    double frameScore = -1;
                    await WaitAsync(frame =>
                    {
                        if (!reader.TryFindPhoneBar(frame, out var barRect, out _)) return false;
                        lastPhoneBar = barRect;
                        found = reader.TryFindIcon(frame, out icon, out frameScore, barRect);
                        return true;
                    }, remaining);
                    if (frameScore > bestScore)
                    {
                        bestScore = frameScore;
                        bestPoint = icon;
                    }
                    try
                    {
                        if (found)
                        {
                            // Wait for the icon to stop scrolling BEFORE hovering over it, because
                            // hovering highlights/scales the icon and can drop template match score.
                            if (stableIcon is { } prev && Math.Abs(prev.X - icon.X) < .01 &&
                                Math.Abs(prev.Y - icon.Y) < .01)
                            {
                                Send(() => input.MoveCursorNormalized(lease, icon.X, icon.Y));
                                await Delay(40);
                                Send(() => input.LeftClick(lease));
                                break;
                            }
                            stableIcon = icon;
                            await Delay(100);
                            continue;
                        }
                        stableIcon = null;
                        if (!positioned)
                        {
                            var scrollPoint = reader.GetPhoneScrollPoint(lastPhoneBar);
                            Send(() => input.MoveCursorNormalized(lease, scrollPoint.X, scrollPoint.Y));
                            positioned = true;
                            await Delay(40);
                            continue;
                        }
                        Send(() => input.ScrollWheel(lease, -2));
                        scrollSteps++;
                        if (scrollSteps % 6 == 0)
                        {
                            // Briefly park the cursor outside the phone panel so no hovered icon obscures matching.
                            await Delay(120);
                            var parkPoint = reader.GetPhoneParkPoint(lastPhoneBar);
                            Send(() => input.MoveCursorNormalized(lease, parkPoint.X, parkPoint.Y));
                            positioned = false;
                            await Delay(140);
                            continue;
                        }
                    }
                    catch (Interrupted error) when (error.Reason == GuardStopReason.StaleFrame)
                    {
                        // Send rejected the command before dispatch. Recheck both the phone
                        // and icon on a new frame within the original search deadline.
                        continue;
                    }
                    await Delay(140);
                }
                await Delay(1940);
                var body = await QuestionAsync(false);
                observed = body.Text;
                await ClickAsync(RescueDialogReader.AdvancePoint, frame => reader.Read(frame, false, lines).Text == observed);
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
                    await ClickAsync(RescueDialogReader.CancelPoint, frame => MatchesOption(frame, cancel: true));
                    await ClosePhoneAsync();
                    return new(observed, false, true, GuardStopReason.SceneBlocked);
                }

                await ClickAsync(RescueDialogReader.ConfirmPoint, frame => MatchesOption(frame, cancel: false));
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

        int RemainingMs(long started, int timeout)
        {
            int remaining = timeout - (int)clock.GetElapsedTime(started).TotalMilliseconds;
            if (remaining <= 0) throw new Interrupted(GuardStopReason.Timeout);
            return remaining;
        }

        GuardStopReason CheckEvidence()
        {
            var reason = guard.CheckFrame(evidence, SceneGuard.NormalMaxAge);
            // WGC can stop publishing on a static phone or dialog. Never reuse a superseded page.
            if (reason == GuardStopReason.StaleFrame && evidence.Perception is { } snapshot &&
                snapshot.FrameSeq == capture.CurrentFrameSeq && snapshot.Frame.CapturedTimestamp <= clock.GetTimestamp() &&
                !SceneGuard.IsPlayable(snapshot))
                return GuardStopReason.None;
            return reason;
        }

        void Send(Func<bool> dispatch)
        {
            stop.ThrowIfCancellationRequested();
            var reason = CheckEvidence();
            if (reason != GuardStopReason.None)
                throw new Interrupted(reason);
            if (!dispatch()) throw new Interrupted(GuardStopReason.InputDenied);
        }

        bool MatchesOption(CaptureFrameRef frame, bool cancel)
        {
            var result = reader.Read(frame, true, lines);
            return result.Text == observed && !result.OptionConflict &&
                (cancel ? result.HasCancelOption : result.HasConfirmOption);
        }

        async Task ClickAsync(ClientPoint point, Func<CaptureFrameRef, bool> matches)
        {
            Send(() => input.MoveCursorNormalized(lease, point.X, point.Y));
            await Delay(25);
            // The hover can both change the page and exhaust the original frame budget.
            await WaitAsync(matches, 2000);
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
            int hits = 0;
            long started = clock.GetTimestamp(), lastEscape = started, lastWorldFrame = -1;
            while (true)
            {
                await WaitAsync(frame =>
                {
                    if (guard.CheckWorld(evidence, SceneGuard.NormalMaxAge) == GuardStopReason.None)
                    {
                        if (frame.Info.FrameSeq != lastWorldFrame) hits++;
                        lastWorldFrame = frame.Info.FrameSeq;
                        return hits >= 2;
                    }
                    hits = 0;
                    return retryClose && clock.GetElapsedTime(lastEscape).TotalMilliseconds >= 2500
                        && reader.PhoneVisible(frame);
                }, RemainingMs(started, 25_000));
                if (hits >= 2) return;
                await TogglePhoneAsync();
                lastEscape = clock.GetTimestamp();
            }
        }

        async Task WaitPhoneAsync(bool advanceRescue)
        {
            int timeoutMs = advanceRescue ? 25000 : 12000;
            long started = clock.GetTimestamp();
            while (clock.GetElapsedTime(started).TotalMilliseconds < timeoutMs)
            {
                int remaining = RemainingMs(started, timeoutMs);
                bool phone = false;
                await WaitAsync(frame =>
                {
                    phone = reader.PhoneVisible(frame);
                    return phone || advanceRescue && IsProgress(frame);
                }, remaining);
                if (phone) return;
                await ClickAsync(RescueDialogReader.AdvancePoint, IsProgress);
                await Delay(1400);
            }
            throw new Interrupted(GuardStopReason.Timeout);
        }

        bool IsProgress(CaptureFrameRef frame) => reader.Read(frame, false, lines).Text is RescueText.Arriving or RescueText.Success;

        async Task<RescueDialogObservation> QuestionAsync(bool options)
        {
            RescueDialogObservation? result = null;
            await WaitAsync(frame =>
            {
                result = reader.Read(frame, options, lines);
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
                bool allowStatic = clock.GetElapsedTime(start) >= StaticFrameDelay;
                using (var frame = capture.TryAcquireLatestFrame(allowStatic ? 0 : sequence))
                {
                    if (frame is not null && (allowStatic || frame.Info.CapturedTimestamp >= start))
                    {
                        sequence = Math.Max(sequence, frame.Info.FrameSeq);
                        var snapshot = await perception.GetSnapshotAsync(frame, PerceptionMask.Scene, stop).ConfigureAwait(false);
                        if (snapshot.Frame != frame.Info) throw new Interrupted(GuardStopReason.InvalidEvidence);
                        evidence = evidence with { Perception = snapshot, NowTimestamp = clock.GetTimestamp() };
                        var reason = CheckEvidence();
                        if (reason == GuardStopReason.None && match(frame))
                        {
                            reason = CheckEvidence();
                            if (reason == GuardStopReason.None) return;
                        }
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
