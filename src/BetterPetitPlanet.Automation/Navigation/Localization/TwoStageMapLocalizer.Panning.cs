using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Localization;

public sealed partial class TwoStageMapLocalizer
{
    private async Task<Uv?> CenterNameplateAtMinAsync(MapMetadata meta, GridPoint? prior, CancellationToken ct)
    {
        bool preferSouthDockUnhide = prior is not { } priorPt || priorPt.Row >= meta.Spec.Height * 0.45;
        bool foundOnce = false;
        bool retried = false;
        Uv? prevAnchor = null;
        Uv? prevOffScreen = null;
        int stagnantSteps = 0;
        bool horizontalClamped = false;
        bool verticalClamped = false;
        int offScreenStagnant = 0;
        int unhideSteps = 0;
        int continuePanSteps = 0;
        int offScreenPanMs = 120;
        double dampingX = 1.0;
        double dampingY = 1.0;
        KeyMask lastPanKeys = KeyMask.None;
        KeyMask lastKeyX = KeyMask.None;
        KeyMask lastKeyY = KeyMask.None;

        for (int step = 0; step <= _options.MaxMinPanSteps;)
        {
            using var frame = await CaptureRequiredAsync(ct).ConfigureAwait(false);
            var tpl = GetScopedTemplate(meta.Key, frame.Viewport, isMaxZoom: false);
            var det = _nameplateDetector.Detect(frame.Image, isMaxZoom: false, tpl, _options.ExpectedPlayerName);
            var anchorUv = new Uv(det.Anchor.X, det.Anchor.Y);
            var labelUv = new Uv(det.LabelCenter.X, det.LabelCenter.Y);

            if (det.State == NameplateState.InView)
            {
                if (!foundOnce) { foundOnce = true; _lastStages.Add(MapLocalizeStage.MinNameplateFound); }
                UpdateTemplateCache(meta.Key, frame.Viewport, isMaxZoom: false, frame.Image, det);
                if (prevAnchor is { } prev &&
                    Math.Abs(anchorUv.X - prev.X) < 0.015 &&
                    Math.Abs(anchorUv.Y - prev.Y) < 0.015)
                {
                    stagnantSteps++;
                }
                else
                {
                    stagnantSteps = 0;
                }
                prevAnchor = anchorUv;
                continuePanSteps = 0;

                if (stagnantSteps >= 2)
                {
                    horizontalClamped |= lastPanKeys is KeyMask.A or KeyMask.D;
                    verticalClamped |= lastPanKeys is KeyMask.W or KeyMask.S;
                    stagnantSteps = 0;
                }
                var target = _options.TargetCenter;
                var pan = new Uv(horizontalClamped ? target.X : anchorUv.X,
                    verticalClamped ? target.Y : anchorUv.Y);
                bool relaxedOk = (dampingX < 1.0 || dampingY < 1.0) &&
                    pan.X is >= 0.38 and <= 0.62 && pan.Y is >= 0.30 and <= 0.56;
                if (IsInside(_options.MinSafeBox, pan) || relaxedOk || step == _options.MaxMinPanSteps)
                {
                    _lastStages.Add(MapLocalizeStage.MinCentered);
                    return anchorUv;
                }

                double ex = pan.X - target.X;
                double ey = pan.Y - target.Y;
                bool moveX = Math.Abs(ex) >= Math.Abs(ey);
                KeyMask nextKey = moveX ? (ex > 0 ? KeyMask.D : KeyMask.A) : (ey > 0 ? KeyMask.S : KeyMask.W);
                if (moveX)
                {
                    if (IsOppositeHorizontal(lastKeyX, nextKey)) dampingX = Math.Max(0.25, dampingX * 0.5);
                    lastKeyX = nextKey;
                }
                else
                {
                    if (IsOppositeVertical(lastKeyY, nextKey)) dampingY = Math.Max(0.25, dampingY * 0.5);
                    lastKeyY = nextKey;
                }
                lastPanKeys = await PanTowardCenterAsync(pan, isMaxZoom: false, ct, damping: moveX ? dampingX : dampingY).ConfigureAwait(false);
                step++;
                continue;
            }

            if (det.State == NameplateState.OffScreen && det.OffScreenDirection is { } rawDir && step < _options.MaxMinPanSteps)
            {
                var dir = new Uv(rawDir.X, rawDir.Y);
                offScreenStagnant = PointerStalled(prevOffScreen, labelUv) ? offScreenStagnant + 1 : 0;
                prevOffScreen = labelUv;

                if (offScreenStagnant >= 2)
                {
                    return new Uv(
                        Math.Clamp(_options.TargetCenter.X + dir.X * 0.40, 0.05, 0.95),
                        Math.Clamp(_options.TargetCenter.Y + dir.Y * 0.35, 0.10, 0.75));
                }

                KeyMask dirKeys = DirectionToKeys(dir.X, dir.Y);
                if (IsOppositeVertical(lastKeyY, dirKeys) || IsOppositeHorizontal(lastKeyX, dirKeys))
                    offScreenPanMs = Math.Max(35, offScreenPanMs / 2);
                if ((dirKeys & (KeyMask.A | KeyMask.D)) != KeyMask.None) lastKeyX = dirKeys & (KeyMask.A | KeyMask.D);
                if ((dirKeys & (KeyMask.W | KeyMask.S)) != KeyMask.None) lastKeyY = dirKeys & (KeyMask.W | KeyMask.S);

                lastPanKeys = await PanByDirectionAsync(dir.X, dir.Y, TimeSpan.FromMilliseconds(offScreenPanMs), ct).ConfigureAwait(false);
                step++;
                continue;
            }

            if (!retried)
            {
                retried = true;
                await _delayAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                continue;
            }

            if (lastPanKeys != KeyMask.None && continuePanSteps < 2 && step < _options.MaxMinPanSteps)
            {
                continuePanSteps++;
                step++;
                var hold250 = TimeSpan.FromMilliseconds(250);
                await _input.HoldAsync(lastPanKeys, hold250, ct).ConfigureAwait(false);
                _activeOdometry?.RecordPan(lastPanKeys, hold250, isMaxZoom: false);
                await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
                continue;
            }

            if (unhideSteps < 2 && step < _options.MaxMinPanSteps)
            {
                var unhideKey = (unhideSteps == 0) == preferSouthDockUnhide ? KeyMask.S : KeyMask.W;
                int unhideMs = unhideSteps == 0 ? 240 : 480;
                unhideSteps++;
                step++;
                lastPanKeys = unhideKey;
                var unhideHold = TimeSpan.FromMilliseconds(unhideMs);
                await _input.HoldAsync(unhideKey, unhideHold, ct).ConfigureAwait(false);
                _activeOdometry?.RecordPan(unhideKey, unhideHold, isMaxZoom: false);
                await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
                continue;
            }

            if (_options.MaxMinPanSteps > 0 && prior is { } edgePrior)
            {
                return new Uv(
                    Math.Clamp(edgePrior.Col / Math.Max(1, meta.Spec.Width), 0.08, 0.92),
                    Math.Clamp(edgePrior.Row / Math.Max(1, meta.Spec.Height), 0.12, 0.72));
            }

            throw NameplateFailure(frame, false, det, "player nameplate not found at minimum zoom.");
        }

        throw Failure(LocalizationFailure.CenteringBudgetExceeded, "Could not center player nameplate within minimum-zoom pan budget.");
    }

    private static bool PointerStalled(Uv? previous, Uv current) =>
        previous is { } p && Math.Abs(current.X - p.X) < 0.012 && Math.Abs(current.Y - p.Y) < 0.012;

    internal async Task<(CapturedNavFrame Frame, PlayerNameplateDetection Detection)?> AcquireAndFineCenterAtMaxAsync(
        MapKey mapKey, Uv? minAnchor, bool canFallback, CancellationToken ct)
    {
        int recoverySteps = 0;
        Uv? previousPointer = null;
        Uv? previousRecoveryDir = null;
        int recoveryPanMs = 110;
        int stalledPans = 0;
        double fineDampingX = 1.0;
        double fineDampingY = 1.0;
        KeyMask lastKeyX = KeyMask.None;
        KeyMask lastKeyY = KeyMask.None;
        bool hadReversal = false;

        for (int step = 0; step <= _options.MaxFinePanSteps;)
        {
            var frame = await CaptureRequiredAsync(ct).ConfigureAwait(false);
            var tpl = GetScopedTemplate(mapKey, frame.Viewport, isMaxZoom: true);
            var det = _nameplateDetector.Detect(frame.Image, isMaxZoom: true, tpl, _options.ExpectedPlayerName);
            var anchorUv = new Uv(det.Anchor.X, det.Anchor.Y);
            var labelUv = new Uv(det.LabelCenter.X, det.LabelCenter.Y);

            if (det.State != NameplateState.InView)
            {
                using (frame)
                {
                    if (det.State == NameplateState.OffScreen && det.OffScreenDirection is { } rawDir && recoverySteps < 6)
                    {
                        var dir = new Uv(rawDir.X, rawDir.Y);
                        stalledPans = PointerStalled(previousPointer, labelUv) ? stalledPans + 1 : 0;
                        if (stalledPans < 2)
                        {
                            if ((previousPointer is null || stalledPans > 0) && minAnchor is { } min)
                                dir = ConstrainEdgePan(min, dir, _options.MinSafeBox);
                            KeyMask dirKeys = DirectionToKeys(dir.X, dir.Y);
                            bool reversed = (previousRecoveryDir is { } prevDir && (dir.X * prevDir.X + dir.Y * prevDir.Y) < -0.5)
                                || IsOppositeVertical(lastKeyY, dirKeys)
                                || IsOppositeHorizontal(lastKeyX, dirKeys);
                            if (reversed)
                            {
                                recoveryPanMs = Math.Max(30, recoveryPanMs / 2);
                                hadReversal = true;
                            }
                            previousRecoveryDir = dir;
                            previousPointer = labelUv;
                            if ((dirKeys & (KeyMask.A | KeyMask.D)) != KeyMask.None) lastKeyX = dirKeys & (KeyMask.A | KeyMask.D);
                            if ((dirKeys & (KeyMask.W | KeyMask.S)) != KeyMask.None) lastKeyY = dirKeys & (KeyMask.W | KeyMask.S);
                            recoverySteps++;
                            await PanByDirectionAsync(dir.X, dir.Y, TimeSpan.FromMilliseconds(recoveryPanMs), ct, isMaxZoom: true).ConfigureAwait(false);
                            continue;
                        }
                    }

                    if (det.State == NameplateState.NotFound && recoverySteps < 4)
                    {
                        previousPointer = null;
                        double dx, dy;
                        if (minAnchor is { } anchor && !IsInside(_options.MinSafeBox, anchor))
                        {
                            double ex = anchor.X - _options.TargetCenter.X;
                            double ey = anchor.Y - _options.TargetCenter.Y;
                            double absX = Math.Abs(ex);
                            double absY = Math.Abs(ey);
                            double scale = Math.Max(1e-6, Math.Max(absX, absY));
                            dx = absX >= absY * 0.85 ? ex / scale : 0.0;
                            dy = absY >= absX * 0.85 ? ey / scale : 0.0;
                        }
                        else
                        {
                            (dx, dy) = (recoverySteps % 4) switch
                            {
                                0 => (-0.707, -0.707),
                                1 => (-1.0, 0.0),
                                2 => (0.707, -0.707),
                                _ => (-0.707, 0.707)
                            };
                        }
                        recoverySteps++;
                        await PanByDirectionAsync(dx, dy, TimeSpan.FromMilliseconds(110), ct, isMaxZoom: true).ConfigureAwait(false);
                        continue;
                    }

                    if (!canFallback)
                        throw NameplateFailure(frame, true, det, "player nameplate lost at max zoom after fallback.");
                    return null;
                }
            }

            previousPointer = null;
            UpdateTemplateCache(mapKey, frame.Viewport, isMaxZoom: true, frame.Image, det);
            bool usableAfterReversal = hadReversal &&
                anchorUv.X is >= 0.26 and <= 0.74 &&
                anchorUv.Y is >= 0.22 and <= 0.60;
            if (IsInside(_options.MaxSafeBox, anchorUv) || usableAfterReversal || step == _options.MaxFinePanSteps)
                return (frame, det);

            double errX = anchorUv.X - _options.TargetCenter.X;
            double errY = anchorUv.Y - _options.TargetCenter.Y;
            bool panX = Math.Abs(errX) >= Math.Abs(errY);
            KeyMask fineKey = panX ? (errX > 0 ? KeyMask.D : KeyMask.A) : (errY > 0 ? KeyMask.S : KeyMask.W);
            if (panX)
            {
                if (IsOppositeHorizontal(lastKeyX, fineKey))
                {
                    fineDampingX = Math.Max(0.25, fineDampingX * 0.5);
                    recoveryPanMs = Math.Max(30, recoveryPanMs / 2);
                    hadReversal = true;
                }
                lastKeyX = fineKey;
            }
            else
            {
                if (IsOppositeVertical(lastKeyY, fineKey))
                {
                    fineDampingY = Math.Max(0.25, fineDampingY * 0.5);
                    recoveryPanMs = Math.Max(30, recoveryPanMs / 2);
                    hadReversal = true;
                }
                lastKeyY = fineKey;
            }

            frame.Dispose();
            await PanTowardCenterAsync(anchorUv, isMaxZoom: true, ct, damping: panX ? fineDampingX : fineDampingY).ConfigureAwait(false);
            step++;
        }
        throw Failure(LocalizationFailure.CenteringBudgetExceeded, "No maximum-zoom pan steps available.");
    }

    public static Uv ConstrainEdgePan(Uv min, Uv dir, UvRect safe)
    {
        if (min.Y >= safe.Top && min.Y <= safe.Bottom &&
            ((min.X < safe.Left && dir.X < -0.25) || (min.X > safe.Right && dir.X > 0.25)))
            return new Uv(dir.X, 0);
        if (min.X >= safe.Left && min.X <= safe.Right &&
            ((min.Y < safe.Top && dir.Y < -0.25) || (min.Y > safe.Bottom && dir.Y > 0.25)))
            return new Uv(0, dir.Y);
        return dir;
    }

    public static int ComputePanHoldMs(
        double errorUv,
        bool isVertical,
        bool isMaxZoom,
        double damping = 1.0,
        int maxHoldMs = -1)
    {
        double gainMs = isMaxZoom
            ? (isVertical ? 190.0 : 280.0)
            : (isVertical ? 230.0 : 300.0);
        int defaultMaxMs = isMaxZoom ? 110 : 140;
        int capMs = maxHoldMs > 0 ? Math.Min(maxHoldMs, defaultMaxMs) : defaultMaxMs;
        int minMs = Math.Min(20, capMs);
        int raw = (int)Math.Round(Math.Abs(errorUv) * gainMs * Math.Clamp(damping, 0.25, 1.0));
        return Math.Clamp(raw, minMs, capMs);
    }

    private static KeyMask DirectionToKeys(double dx, double dy)
    {
        KeyMask keys = KeyMask.None;
        if (dx > 0.25) keys |= KeyMask.D; else if (dx < -0.25) keys |= KeyMask.A;
        if (dy > 0.25) keys |= KeyMask.S; else if (dy < -0.25) keys |= KeyMask.W;
        return keys == KeyMask.None ? KeyMask.W : keys;
    }

    private static bool IsOppositeVertical(KeyMask prev, KeyMask next) =>
        (prev.HasFlag(KeyMask.W) && next.HasFlag(KeyMask.S)) ||
        (prev.HasFlag(KeyMask.S) && next.HasFlag(KeyMask.W));

    private static bool IsOppositeHorizontal(KeyMask prev, KeyMask next) =>
        (prev.HasFlag(KeyMask.A) && next.HasFlag(KeyMask.D)) ||
        (prev.HasFlag(KeyMask.D) && next.HasFlag(KeyMask.A));

    private async Task<KeyMask> PanTowardCenterAsync(Uv pos, bool isMaxZoom, CancellationToken ct, int maxHoldMs = -1, double damping = 1.0)
    {
        double ex = pos.X - _options.TargetCenter.X;
        double ey = pos.Y - _options.TargetCenter.Y;
        KeyMask key;
        int ms;
        if (Math.Abs(ex) >= Math.Abs(ey))
        {
            ms = ComputePanHoldMs(ex, isVertical: false, isMaxZoom: isMaxZoom, damping: damping, maxHoldMs: maxHoldMs);
            key = ex > 0 ? KeyMask.D : KeyMask.A;
        }
        else
        {
            ms = ComputePanHoldMs(ey, isVertical: true, isMaxZoom: isMaxZoom, damping: damping, maxHoldMs: maxHoldMs);
            key = ey > 0 ? KeyMask.S : KeyMask.W;
        }
        var hold = TimeSpan.FromMilliseconds(ms);
        await _input.HoldAsync(key, hold, ct).ConfigureAwait(false);
        _activeOdometry?.RecordPan(key, hold, isMaxZoom);
        await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
        return key;
    }

    private async Task<KeyMask> PanByDirectionAsync(double dx, double dy, TimeSpan hold, CancellationToken ct, bool isMaxZoom = false)
    {
        KeyMask keys = DirectionToKeys(dx, dy);
        await _input.HoldAsync(keys, hold, ct).ConfigureAwait(false);
        _activeOdometry?.RecordPan(keys, hold, isMaxZoom);
        await _delayAsync(_options.PanSettle, ct).ConfigureAwait(false);
        return keys;
    }

    private Mat? GetScopedTemplate(MapKey map, NormalizedViewport vp, bool isMaxZoom) =>
        _cachedPlateScope == (map, vp.Width, vp.Height, isMaxZoom) ? _cachedPlateTemplate : null;

    private void UpdateTemplateCache(MapKey map, NormalizedViewport vp, bool isMaxZoom, Mat frameBGR, PlayerNameplateDetection det)
    {
        if (det.IsTemplateRecovery || det.State != NameplateState.InView) return;
        var extracted = PlayerNameplateDetector.ExtractTemplateForCaching(frameBGR, det);
        if (extracted is null) return;
        _cachedPlateTemplate?.Dispose();
        _cachedPlateTemplate = extracted;
        _cachedPlateScope = (map, vp.Width, vp.Height, isMaxZoom);
    }

    private int TransitionPolls(TimeSpan interval) => (int)Math.Ceiling(_options.TransitionTimeout.TotalMilliseconds /
        (interval > TimeSpan.Zero ? interval.TotalMilliseconds : 80));

    private async Task<bool> WaitForFramesAsync(Func<Mat, bool> predicate, int requiredHits, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + (long)_options.TransitionTimeout.TotalMilliseconds;
        int hits = 0;
        for (int i = 0; i < TransitionPolls(_options.PollInterval) && Environment.TickCount64 < deadline; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
            hits = frame is not null && !frame.Image.Empty() && predicate(frame.Image) ? hits + 1 : 0;
            if (hits >= requiredHits) return true;
            await _delayAsync(_options.PollInterval, ct).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<CapturedNavFrame> CaptureRequiredAsync(CancellationToken ct)
    {
        var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false);
        return frame ?? throw Failure(LocalizationFailure.MapOpenFailed, "Capture frame unavailable.");
    }

    private static bool IsInside(UvRect box, Uv pt) =>
        pt.X >= box.Left && pt.X <= box.Right && pt.Y >= box.Top && pt.Y <= box.Bottom;
}
