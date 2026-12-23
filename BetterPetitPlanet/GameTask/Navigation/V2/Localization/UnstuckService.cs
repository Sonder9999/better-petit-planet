using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

public sealed record RescueCooldownRecord(
    RescueIntent LastIntent,
    long? ConfirmedAtMs,
    long? HudReadyAtMs,
    RescueText LastText,
    long? NextProbeAtMs,
    int ProbeCount);

public sealed record UnstuckTimingOptions
{
    public TimeSpan KeyHold { get; init; } = TimeSpan.FromMilliseconds(55);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(120);
    public TimeSpan PhoneOpenWait { get; init; } = TimeSpan.FromMilliseconds(900);
    public int PhoneScrollDetents { get; init; } = -8;
    public int MaxPhoneScrollAttempts { get; init; } = 2;
    public TimeSpan PhoneScrollSpacing { get; init; } = TimeSpan.FromMilliseconds(63);
    public TimeSpan PhoneScrollSettle { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan DialogTypingWait { get; init; } = TimeSpan.FromMilliseconds(1940);
    public TimeSpan OptionAppearWait { get; init; } = TimeSpan.FromMilliseconds(570);
    public TimeSpan DialogueAdvanceWait { get; init; } = TimeSpan.FromMilliseconds(1400);
    public TimeSpan PostRescueSettle { get; init; } = TimeSpan.FromMilliseconds(1200);
    public TimeSpan StageTimeout { get; init; } = TimeSpan.FromSeconds(12);
    public int MaxProbes { get; init; } = 3;
    // Observed upper bound from Phase 0.1 cooling transition window (22.263, 57.975] s.
    // Used ONLY to schedule the next non-destructive probe; never treated as ground truth.
    public long ObservedCoolingProbeHintMs { get; init; } = 58_000;
}

public sealed class UnstuckService : IUnstuckService
{
    private readonly INavInput _input;
    private readonly ICaptureFrameSource _frames;
    private readonly RescueDialogReader _reader;
    private readonly MapMetadata _map;
    private readonly string _windowScopeKey;
    private readonly UnstuckTimingOptions _timing;
    private readonly Func<long> _clockMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly ConcurrentDictionary<(string Scope, MapKey Map), RescueCooldownRecord> _states = new();

    public UnstuckService(
        INavInput input,
        ICaptureFrameSource frames,
        RescueDialogReader reader,
        MapMetadata map,
        string windowScopeKey = "default",
        UnstuckTimingOptions? timing = null,
        Func<long>? clockMs = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _windowScopeKey = string.IsNullOrWhiteSpace(windowScopeKey) ? "default" : windowScopeKey;
        _timing = timing ?? new UnstuckTimingOptions();
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _delayAsync = delayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
    }

    public RescueCooldownRecord? GetCooldownState() =>
        _states.TryGetValue((_windowScopeKey, _map.Key), out var record) ? record : null;

    public async Task<RescueResult> UnstuckAsync(RescueIntent intent, CancellationToken ct)
    {
        if (!_map.SupportsRescue)
            return new RescueResult(RescueText.Unknown, false, false, false, null, null, "rescue-unsupported");
        if (intent is RescueIntent.ReturnToEntrance or RescueIntent.ChainToEntrance && _map.Entrance is null)
            return new RescueResult(RescueText.Unknown, false, false, false, null, null, "entrance-missing");

        var existing = GetCooldownState();
        if (intent == RescueIntent.Inspect && existing is { ProbeCount: >= 3 } && existing.ProbeCount >= _timing.MaxProbes)
            return new RescueResult(existing.LastText, false, true, false, null, existing.NextProbeAtMs, "probe-budget-exhausted");

        if (!await ConfirmTwoConsecutiveHudFramesAsync(ct).ConfigureAwait(false))
        {
            if (!await TryRecoverFromOverlayToHudAsync(ct).ConfigureAwait(false))
                return new RescueResult(RescueText.Unknown, false, false, false, null, null, "hud-not-ready");
        }

        var previousMode = _input.Mode;
        _input.Mode = InputMode.Phone;
        string lastEvidence = "phone-open";
        try
        {
            await _input.HoldAsync(KeyMask.Esc, _timing.KeyHold, ct).ConfigureAwait(false);
            await _delayAsync(_timing.PhoneOpenWait, ct).ConfigureAwait(false);
            if (!await WaitForPhoneAsync(ct).ConfigureAwait(false))
                return new RescueResult(RescueText.Unknown, false, false, false, null, null, "phone-not-detected");

            int maxPasses = intent == RescueIntent.ChainToEntrance ? 2 : 1;
            for (int pass = 0; pass < maxPasses; pass++)
            {
                var (foundIcon, iconCenter, iconEvidence) = await TryLocateUnstuckIconInPhoneAsync(ct).ConfigureAwait(false);
                lastEvidence = iconEvidence;
                if (!foundIcon)
                {
                    bool closed = await ClosePhoneToHudAsync(ct).ConfigureAwait(false);
                    return new RescueResult(RescueText.Unknown, false, closed, false, null, null, lastEvidence);
                }

                await _input.ClickAsync(iconCenter, ct).ConfigureAwait(false);
                await _delayAsync(_timing.DialogTypingWait, ct).ConfigureAwait(false);

                var (bodyObs, bodyEvidence) = await ReadStableDialogAsync(ct).ConfigureAwait(false);
                lastEvidence = bodyEvidence;

                if (bodyObs.Text == RescueText.Unknown || bodyObs.OptionConflict)
                {
                    bool hudBack = await TryRecoverFromOverlayToHudAsync(ct).ConfigureAwait(false);
                    SaveState(intent, existing?.ConfirmedAtMs, hudBack ? _clockMs() : existing?.HudReadyAtMs, RescueText.Unknown, existing?.NextProbeAtMs, (existing?.ProbeCount ?? 0) + 1);
                    return new RescueResult(RescueText.Unknown, false, hudBack, false, null, null, lastEvidence);
                }

                if (bodyObs.Text == RescueText.Cooling)
                {
                    await _input.ClickAsync(RescueDialogReader.AdvanceClickPoint, ct).ConfigureAwait(false);
                    await WaitForPhoneAsync(ct).ConfigureAwait(false);
                    bool hudBack = await ClosePhoneToHudAsync(ct).ConfigureAwait(false);
                    long? nextProbe = existing?.HudReadyAtMs is long readyAt
                        ? readyAt + _timing.ObservedCoolingProbeHintMs
                        : _clockMs() + _timing.ObservedCoolingProbeHintMs;
                    SaveState(intent, existing?.ConfirmedAtMs, existing?.HudReadyAtMs, RescueText.Cooling, nextProbe, (existing?.ProbeCount ?? 0) + 1);
                    return new RescueResult(RescueText.Cooling, false, hudBack, false, null, nextProbe, lastEvidence);
                }

                // Confirmed question text (Nearby or Entrance): advance once to expose Confirm / Cancel buttons.
                await _input.ClickAsync(RescueDialogReader.AdvanceClickPoint, ct).ConfigureAwait(false);
                await _delayAsync(_timing.OptionAppearWait, ct).ConfigureAwait(false);

                var (optObs, optEvidence) = await ReadOptionStateAsync(ct).ConfigureAwait(false);
                lastEvidence = optEvidence;

                if (optObs.OptionConflict || optObs.Text != bodyObs.Text || !optObs.HasConfirmOption)
                {
                    SaveState(intent, existing?.ConfirmedAtMs, existing?.HudReadyAtMs, RescueText.Unknown, existing?.NextProbeAtMs, (existing?.ProbeCount ?? 0) + 1);
                    return new RescueResult(RescueText.Unknown, false, false, false, null, null, lastEvidence);
                }

                bool shouldConfirm = (intent == RescueIntent.NorthOnly && optObs.Text == RescueText.Nearby) ||
                                     (intent == RescueIntent.ReturnToEntrance && optObs.Text == RescueText.Entrance) ||
                                     (intent is RescueIntent.Any or RescueIntent.ChainToEntrance && optObs.Text is RescueText.Nearby or RescueText.Entrance);

                if (!shouldConfirm)
                {
                    if (!optObs.HasCancelOption)
                        return new RescueResult(RescueText.Unknown, false, false, false, null, null, lastEvidence);

                    await _input.ClickAsync(RescueDialogReader.CancelClickPoint, ct).ConfigureAwait(false);
                    await WaitForPhoneAsync(ct).ConfigureAwait(false);
                    bool hudBack = await ClosePhoneToHudAsync(ct).ConfigureAwait(false);
                    SaveState(intent, existing?.ConfirmedAtMs, existing?.HudReadyAtMs, optObs.Text, null, (existing?.ProbeCount ?? 0) + 1);
                    return new RescueResult(optObs.Text, false, hudBack, false, null, null, lastEvidence);
                }

                // Execute confirmed rescue action.
                await _input.ClickAsync(RescueDialogReader.ConfirmClickPoint, ct).ConfigureAwait(false);
                long confirmedAt = _clockMs();

                if (optObs.Text == RescueText.Nearby)
                {
                    if (intent == RescueIntent.ChainToEntrance && pass + 1 < maxPasses)
                    {
                        // Nearby rescue returns directly to the still-open left Phone UI; stay in Phone and trigger Entrance directly.
                        bool phoneBack = await WaitForNearbyPhoneReturnAsync(ct).ConfigureAwait(false);
                        SaveState(intent, confirmedAt, null, RescueText.Nearby, null, 0);
                        if (!phoneBack)
                            return new RescueResult(RescueText.Nearby, true, false, true, null, null, lastEvidence);
                        await _delayAsync(_timing.PhoneScrollSettle, ct).ConfigureAwait(false);
                        continue;
                    }

                    bool hudBack = await CompleteNearbyRescueAsync(ct).ConfigureAwait(false);
                    if (hudBack) await _delayAsync(_timing.PostRescueSettle, ct).ConfigureAwait(false);
                    long hudAt = _clockMs();
                    SaveState(intent, confirmedAt, hudBack ? hudAt : null, RescueText.Nearby, null, 0);
                    return new RescueResult(RescueText.Nearby, true, hudBack, true, null, null, lastEvidence);
                }

                // Entrance return goes directly through loading into 3D HUD without reopening or pressing Esc.
                bool entranceHud = await WaitForTwoConsecutiveHudFramesAsync(ct).ConfigureAwait(false);
                if (entranceHud) await _delayAsync(_timing.PostRescueSettle, ct).ConfigureAwait(false);
                long readyTime = _clockMs();
                long? nextCoolingProbe = entranceHud ? readyTime + _timing.ObservedCoolingProbeHintMs : null;
                SaveState(intent, confirmedAt, entranceHud ? readyTime : null, RescueText.Entrance, nextCoolingProbe, 0);
                return new RescueResult(RescueText.Entrance, true, entranceHud, true, _map.Entrance, nextCoolingProbe, lastEvidence);
            }

            return new RescueResult(RescueText.Unknown, false, false, false, null, null, lastEvidence);
        }
        finally
        {
            _input.Mode = previousMode;
        }
    }

    private async Task<(bool Found, Uv Center, string EvidenceId)> TryLocateUnstuckIconInPhoneAsync(CancellationToken ct)
    {
        double bestScore = -1;
        string lastSize = "null";
        string lastEvidence;
        Uv scrollPoint = RescueDialogReader.PhoneListScrollPoint;

        using (var initialFrame = await CaptureRequiredAsync(ct).ConfigureAwait(false))
        {
            lastEvidence = initialFrame.FrameId;
            lastSize = $"{initialFrame.Image.Width}x{initialFrame.Image.Height}";
            scrollPoint = _reader.GetPhoneScrollPoint(initialFrame.Image);
            if (_reader.TryFindUnstuckIcon(initialFrame.Image, out var initialCenter, out double initialScore))
                return (true, initialCenter, lastEvidence);
            bestScore = Math.Max(bestScore, initialScore);
        }

        if (!_reader.HasUnstuckIconTemplate)
            return (false, default, lastEvidence);

        int maxScrolls = Math.Max(0, _timing.MaxPhoneScrollAttempts);
        for (int attempt = 0; attempt < maxScrolls; attempt++)
        {
            await _input.ScrollAsync(scrollPoint, _timing.PhoneScrollDetents, _timing.PhoneScrollSpacing, ct).ConfigureAwait(false);
            await _delayAsync(_timing.PhoneScrollSettle, ct).ConfigureAwait(false);

            using var scrolledFrame = await CaptureRequiredAsync(ct).ConfigureAwait(false);
            lastEvidence = scrolledFrame.FrameId;
            lastSize = $"{scrolledFrame.Image.Width}x{scrolledFrame.Image.Height}";
            if (_reader.TryFindUnstuckIcon(scrolledFrame.Image, out var center, out double score))
                return (true, center, lastEvidence);
            bestScore = Math.Max(bestScore, score);
        }

        Serilog.Log.Warning("Unstuck icon not found in phone menu: size={Size} bestScore={Score:F4} scrolls={Scrolls}",
            lastSize, bestScore, maxScrolls);
        return (false, default, lastEvidence);
    }

    private async Task<bool> CompleteNearbyRescueAsync(CancellationToken ct)
    {
        if (!await WaitForNearbyPhoneReturnAsync(ct).ConfigureAwait(false))
            return false;
        return await ClosePhoneToHudAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> WaitForNearbyPhoneReturnAsync(CancellationToken ct)
    {
        // On slower hardware or higher-latency servers, rescue fade + teleport + phone re-open can exceed 12s.
        long timeoutMs = Math.Max(25_000, (long)_timing.StageTimeout.TotalMilliseconds);
        long deadline = _clockMs() + timeoutMs;
        while (_clockMs() <= deadline)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            if (frame is not null)
            {
                if (_reader.IsPhoneVisible(frame.Image, out _))
                    return true;

                // Never treat "成功抵达安全地点！" as HUD ready; keep advancing until Phone returns.
                if (_reader.IsArrivingOrSuccessDialogue(frame.Image, out _))
                {
                    await _input.ClickAsync(RescueDialogReader.AdvanceClickPoint, ct).ConfigureAwait(false);
                    await _delayAsync(_timing.DialogueAdvanceWait, ct).ConfigureAwait(false);
                    continue;
                }
            }
            await _delayAsync(_timing.PollInterval, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> TryRecoverFromOverlayToHudAsync(CancellationToken ct)
    {
        var previousMode = _input.Mode;
        _input.Mode = InputMode.Phone;
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
                if (frame is null) return false;

                if (_reader.IsHudVisible(frame.Image, out _))
                    return await ConfirmTwoConsecutiveHudFramesAsync(ct).ConfigureAwait(false);

                if (_reader.IsPhoneVisible(frame.Image, out _))
                {
                    Serilog.Log.Warning("Unstuck recovery detected open Phone menu (attempt {Attempt}); closing with Esc.", attempt + 1);
                    if (await ClosePhoneToHudAsync(ct).ConfigureAwait(false))
                        return true;
                    continue;
                }

                if (RescueDialogReader.HasCreamDialogueBubble(frame.Image))
                {
                    Serilog.Log.Warning("Unstuck recovery detected open cream dialogue bubble (attempt {Attempt}); advancing/cancelling to restore 3D HUD.", attempt + 1);
                    await _input.ClickAsync(RescueDialogReader.AdvanceClickPoint, ct).ConfigureAwait(false);
                    await _delayAsync(TimeSpan.FromMilliseconds(650), ct).ConfigureAwait(false);

                    using var afterAdv = await _frames.CaptureAsync(ct).ConfigureAwait(false);
                    if (afterAdv is not null)
                    {
                        if (_reader.IsHudVisible(afterAdv.Image, out _))
                            return await ConfirmTwoConsecutiveHudFramesAsync(ct).ConfigureAwait(false);
                        if (_reader.IsPhoneVisible(afterAdv.Image, out _))
                        {
                            if (await ClosePhoneToHudAsync(ct).ConfigureAwait(false))
                                return true;
                            continue;
                        }
                        if (RescueDialogReader.HasCreamDialogueBubble(afterAdv.Image))
                        {
                            await _input.ClickAsync(RescueDialogReader.CancelClickPoint, ct).ConfigureAwait(false);
                            await _delayAsync(TimeSpan.FromMilliseconds(650), ct).ConfigureAwait(false);
                        }
                    }
                    continue;
                }

                break;
            }
            return await ConfirmTwoConsecutiveHudFramesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _input.Mode = previousMode;
        }
    }

    private async Task<bool> ClosePhoneToHudAsync(CancellationToken ct)
    {
        await _input.HoldAsync(KeyMask.Esc, _timing.KeyHold, ct).ConfigureAwait(false);
        return await WaitForTwoConsecutiveHudFramesAsync(ct, phoneRetries: 2).ConfigureAwait(false);
    }

    private async Task<bool> ConfirmTwoConsecutiveHudFramesAsync(CancellationToken ct)
    {
        int hits = 0;
        double lastScore = -1;
        string lastSize = "null";
        for (int i = 0; i < 4; i++)
        {
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            if (frame is not null)
            {
                lastSize = $"{frame.Image.Width}x{frame.Image.Height}";
                if (_reader.IsHudVisible(frame.Image, out lastScore))
                {
                    hits++;
                    if (hits >= 2) return true;
                }
                else hits = 0;
            }
            else hits = 0;
            if (i < 3) await _delayAsync(_timing.PollInterval, ct).ConfigureAwait(false);
        }
        Serilog.Log.Warning("Unstuck HUD check failed: size={Size} lastScore={Score:F4}", lastSize, lastScore);
        return false;
    }

    private async Task<bool> WaitForTwoConsecutiveHudFramesAsync(CancellationToken ct, int phoneRetries = 0)
    {
        long deadline = _clockMs() + (long)_timing.StageTimeout.TotalMilliseconds;
        long retryAt = _clockMs() + 2500;
        int hits = 0;
        while (_clockMs() <= deadline)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            if (frame is not null && _reader.IsHudVisible(frame.Image, out _))
            {
                hits++;
                if (hits >= 2) return true;
            }
            else
            {
                hits = 0;
                // Esc toggles the phone. A slow HUD transition alone is not evidence it stayed open.
                if (phoneRetries > 0 && frame is not null && _clockMs() >= retryAt &&
                    _reader.IsPhoneVisible(frame.Image, out _) && _clockMs() < deadline)
                {
                    await _input.HoldAsync(KeyMask.Esc, _timing.KeyHold, ct).ConfigureAwait(false);
                    phoneRetries--;
                    retryAt = _clockMs() + 2500;
                }
            }
            await _delayAsync(_timing.PollInterval, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> WaitForPhoneAsync(CancellationToken ct)
    {
        long deadline = _clockMs() + (long)_timing.StageTimeout.TotalMilliseconds;
        while (_clockMs() <= deadline)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            if (frame is not null && _reader.IsPhoneVisible(frame.Image, out _))
                return true;
            await _delayAsync(_timing.PollInterval, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<(RescueDialogObservation Obs, string EvidenceId)> ReadStableDialogAsync(CancellationToken ct)
    {
        string lastEvidence = "dialog-none";
        RescueDialogObservation last = new(RescueText.Unknown, false, false, false, 0);
        for (int i = 0; i < 4; i++)
        {
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            if (frame is not null)
            {
                lastEvidence = frame.FrameId;
                last = _reader.Read(frame.Image);
                if (last.Text != RescueText.Unknown || last.OptionConflict) return (last, lastEvidence);
            }
            if (i < 3) await _delayAsync(_timing.PollInterval, ct).ConfigureAwait(false);
        }
        return (last, lastEvidence);
    }

    private async Task<(RescueDialogObservation Obs, string EvidenceId)> ReadOptionStateAsync(CancellationToken ct)
    {
        string lastEvidence = "options-none";
        RescueDialogObservation last = new(RescueText.Unknown, false, false, false, 0);
        for (int i = 0; i < 4; i++)
        {
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            if (frame is not null)
            {
                lastEvidence = frame.FrameId;
                last = _reader.Read(frame.Image);
                if (last.OptionConflict || last.HasConfirmOption || last.HasCancelOption) return (last, lastEvidence);
            }
            if (i < 3) await _delayAsync(_timing.PollInterval, ct).ConfigureAwait(false);
        }
        return (last, lastEvidence);
    }

    private async Task<CapturedFrame> CaptureRequiredAsync(CancellationToken ct)
    {
        var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
        return frame ?? throw new LocalizationException(LocalizationFailure.HudNotRestored, "Capture returned null frame.");
    }

    private void SaveState(RescueIntent intent, long? confirmedAt, long? hudReadyAt, RescueText text, long? nextProbe, int probes) =>
        _states[(_windowScopeKey, _map.Key)] = new RescueCooldownRecord(intent, confirmedAt, hudReadyAt, text, nextProbe, probes);
}
