using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Trees;
using OpenCvSharp;
using Serilog;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed class LiveTreeActions(
    INavInput input, ICaptureFrameSource? frames = null, StaminaGuardController? stamina = null,
    nint hwnd = default, Func<Mat, bool>? hudReady = null, Func<Mat, string?>? readText = null,
    MotionProfile? profile = null, CurrentToolDetector? toolDetector = null,
    ToolWheelDetector? wheelDetector = null) : ITreeAxeActions, ITreePickupActions
{
    private static readonly KeyMask[] Directions =
    [
        KeyMask.W, KeyMask.W | KeyMask.D, KeyMask.D, KeyMask.S | KeyMask.D,
        KeyMask.S, KeyMask.S | KeyMask.A, KeyMask.A, KeyMask.W | KeyMask.A
    ];
    private static readonly FishingNormalizedRect Center = new(0.30, 0.20, 0.70, 0.75);
    private static readonly FishingNormalizedRect PickupPrompt = new(0.58, 0.45, 0.86, 0.78);
    private static readonly string[] IgnoredPickupPrompts =
    [
        "雪球", "麦苗", "茬", "浇水", "收获", "施肥", "肥料", "发酵", "移动", "清扫", "确定", "旋转",
        "退出", "摆放", "回收", "收纳", "家具", "装饰", "株", "菊", "花", "绵朵莉", "艾莎莎",
        "对话", "交谈", "制作", "打开", "进入", "切换", "查看", "坐下", "休息"
    ];
    private readonly MotionProfile _profile = profile ?? new();
    private INavigationDigitalTwin? _twin;
    private GroundMotion? _ground;
    private Arrival? _approached;

    internal void Bind(INavigationDigitalTwin twin, GroundMotion ground) => (_twin, _ground) = (twin, ground);

    internal async Task<Arrival> AlignAsync(INavGridProvider grid, AtlasCanopyFilter atlas, TreeStand stand,
        Arrival arrival, CancellationToken ct)
    {
        if (_twin == null || _ground == null || !arrival.IsSafeStand || arrival.ErrorCells > 2.5 ||
            !arrival.Pose.PositionValid || !arrival.Pose.NorthTrusted || !arrival.Pose.PitchLocked ||
            arrival.Pose.State.Layer != stand.Tree.Layer ||
            Math.Abs(NavMath.Wrap180(arrival.Pose.State.CameraYawDeg)) > 1) return arrival;

        var target = stand.Goal.Cell;
        var trunk = stand.Tree.Trunk;
        for (int i = 0; i < 3; i++)
        {
            await Task.Delay(260, ct).ConfigureAwait(false);
            if (await atlas.LocateTrunkAsync(stand, ct).ConfigureAwait(false) is not { } offset) break;
            var point = new GridPoint(trunk.Col - offset.Col, trunk.Row - offset.Row);
            var here = NavMath.Round(point, target.Layer, grid.Metadata.Spec);
            double dx = target.Col - point.Col, dy = target.Row - point.Row;
            double error = NavMath.Distance(dx, dy);
            double distance = NavMath.Distance(offset.Col, offset.Row);
            Log.Information("NavV2 TreeAlign: tree={Id} pass={Pass} dx={X:F2} dy={Y:F2} error={Error:F2} distance={Distance:F2}",
                stand.Tree.Id, i, offset.Col, offset.Row, error, distance);
            if (!grid.TryGet(here, out var cell) || !GridEdgeBuilder.Walkable(cell) || cell.Narrow ||
                cell.StairOnly || cell.NoLanding && !cell.SupportedPerimeter) break;

            double alignTol = Math.Max(stand.Goal.ToleranceCells, .90);
            if ((error <= alignTol || i == 2 && error <= 1.25) && (distance <= 1.8 || i == 2 || error < .35))
            {
                // Require a second observation before correcting odometry.
                await Task.Delay(90, ct).ConfigureAwait(false);
                if (await atlas.LocateTrunkAsync(stand, ct).ConfigureAwait(false) is not { } confirm ||
                    NavMath.Distance(confirm.Col - offset.Col, confirm.Row - offset.Row) > .35) break;
                var fix = new PositionFix(grid.Metadata.Key, point, target.Layer, cell.ElevationM, null,
                    .6, 1, _twin.Current.MonoMs, "tree:" + stand.Tree.Id);
                return arrival with { Pose = _twin.Correct(fix), ErrorCells = error, Fix = fix };
            }
            if (i == 2 || error < .3) break;
            double yaw = NavMath.Bearing(dx, dy);
            var keys = Directions[(int)Math.Round(yaw / 45) % 8];
            var (x, y) = NavMath.Unit(MotionModel.Heading(keys, 0));
            var next = new CellId(here.Col + (int)Math.Round(x), here.Row + (int)Math.Round(y), here.Layer);
            if (here != target && !grid.EdgesFrom(here).Any(e => e.Kind == EdgeKind.Ground && e.To == next))
                break;
            await _ground.ExecuteTurnPulseIfNeededAsync(keys, _profile.PulseMs, ct).ConfigureAwait(false);
            int ms = (int)Math.Round(70 + Math.Min(1, error) * grid.Metadata.Spec.MetersPerCell * 1000 / _profile.Walk);
            await _ground.NudgeAsync(keys, ms, ct).ConfigureAwait(false);
            var pose = _twin.Current;
            arrival = arrival with { Pose = pose, ErrorCells = NavMath.Distance(pose.State.Col - target.Col, pose.State.Row - target.Row) };
        }
        return arrival;
    }

    internal async Task<(bool Mature, Arrival Arrival)> BackstepVerifyAsync(INavGridProvider grid, AtlasCanopyFilter atlas,
        TreeStand stand, Arrival arrival, CancellationToken ct)
    {
        if (_twin == null || _ground == null || !arrival.IsSafeStand || !arrival.Pose.PositionValid ||
            !arrival.Pose.NorthTrusted || Math.Abs(NavMath.Wrap180(arrival.Pose.State.CameraYawDeg)) > 1)
            return (false, arrival);

        var state = _twin.Current.State;
        double dx = stand.Tree.Trunk.Col - state.Col, dy = stand.Tree.Trunk.Row - state.Row;
        if (dy > 0.3 || NavMath.Distance(dx, dy) > 2.3) return (false, arrival);

        var here = NavMath.Round(new(state.Col, state.Row), state.Layer, grid.Metadata.Spec);
        (int Dx, int Dy, KeyMask Back, KeyMask Forward)[] steps =
        [
            (0, 1, KeyMask.S, KeyMask.W),
            (-1, 1, KeyMask.S | KeyMask.A, KeyMask.W | KeyMask.D),
            (1, 1, KeyMask.S | KeyMask.D, KeyMask.W | KeyMask.A)
        ];
        (KeyMask Back, KeyMask Forward)? step = null;
        foreach (var candidate in steps)
        {
            var dest = new CellId(here.Col + candidate.Dx, here.Row + candidate.Dy, here.Layer);
            if (grid.EdgesFrom(here).Any(e => e.Kind == EdgeKind.Ground && e.To == dest))
            {
                step = (candidate.Back, candidate.Forward);
                break;
            }
        }
        if (step is null) return (false, arrival);

        int stepMs = (int)Math.Round(70 + grid.Metadata.Spec.MetersPerCell * 1000 / _profile.Walk);
        await _ground.ExecuteTurnPulseIfNeededAsync(step.Value.Back, _profile.PulseMs, ct).ConfigureAwait(false);
        await _ground.NudgeAsync(step.Value.Back, stepMs, ct).ConfigureAwait(false);
        await Task.Delay(180, ct).ConfigureAwait(false);

        var steppedPose = _twin.Current;
        var steppedArrival = arrival with
        {
            Pose = steppedPose,
            ErrorCells = NavMath.Distance(steppedPose.State.Col - stand.Goal.Cell.Col, steppedPose.State.Row - stand.Goal.Cell.Row)
        };
        bool mature = await atlas.VerifyMatureAsync(stand.Tree, steppedArrival, ct).ConfigureAwait(false);

        await _ground.ExecuteTurnPulseIfNeededAsync(step.Value.Forward, _profile.PulseMs, ct).ConfigureAwait(false);
        await _ground.NudgeAsync(step.Value.Forward, stepMs, ct).ConfigureAwait(false);
        var backPose = _twin.Current;
        var backArrival = arrival with
        {
            Pose = backPose,
            ErrorCells = NavMath.Distance(backPose.State.Col - stand.Goal.Cell.Col, backPose.State.Row - stand.Goal.Cell.Row)
        };
        Log.Information("NavV2 TreeBackstepVerify: tree={Id} mature={Mature} dist={Dist:F2}",
            stand.Tree.Id, mature, NavMath.Distance(stand.Tree.Trunk.Col - backPose.State.Col, stand.Tree.Trunk.Row - backPose.State.Row));
        return (mature, backArrival);
    }

    private async Task<bool> EnsureAxeEquippedAsync(CancellationToken ct)
    {
        if (frames is null || toolDetector is null || wheelDetector is null) return true;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using (var check = await frames.CaptureAsync(ct).ConfigureAwait(false))
            {
                if (check is null || check.Image.Empty()) return false;
                var wheel = wheelDetector.Detect(check.Image, matchSlots: false);
                var tool = toolDetector.Detect(check.Image);
                if (wheel.IsOpen || !tool.TabVisible || hudReady?.Invoke(check.Image) == false) return false;
                if (tool.Tool == FishingToolType.Axe) return true;
            }
            await input.HoldAsync(KeyMask.Tab, TimeSpan.FromMilliseconds(45), ct).ConfigureAwait(false);
            await Task.Delay(260, ct).ConfigureAwait(false);

            Uv? target = null;
            for (int poll = 0; poll < 8; poll++)
            {
                using var wf = await frames.CaptureAsync(ct).ConfigureAwait(false);
                if (wf is null || wf.Image.Empty()) break;
                var wheel = wheelDetector.Detect(wf.Image, matchSlots: true);
                if (wheel.IsOpen)
                {
                    var slot = wheel.SafeSlots.Where(s => s.Tool == FishingToolType.Axe)
                        .OrderByDescending(s => s.Confidence).FirstOrDefault();
                    if (slot?.NormCenter is { } nc)
                    {
                        target = new Uv(nc.X, nc.Y);
                        break;
                    }
                    if (slot is not null)
                    {
                        target = new Uv(slot.Center.X / (double)wf.Image.Width, slot.Center.Y / (double)wf.Image.Height);
                        break;
                    }
                }
                await Task.Delay(80, ct).ConfigureAwait(false);
            }

            // Recheck immediately before dispatch. A closed wheel turns a slot click into a swing.
            using (var check = await frames.CaptureAsync(ct).ConfigureAwait(false))
            {
                if (check is null || check.Image.Empty()) return false;
                if (wheelDetector.Detect(check.Image, matchSlots: false).IsOpen)
                {
                    try
                    {
                        await input.ClickAsync(target ?? new Uv(0.5, 0.5), ct).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex) when (ex.Message.StartsWith("CursorMismatch", StringComparison.Ordinal))
                    {
                        Log.Warning(ex, "Tree tool wheel lost cursor control; verifying HUD before retry");
                    }
                }
            }
            bool closed = false;
            for (int confirm = 0; confirm < 14; confirm++)
            {
                await Task.Delay(90, ct).ConfigureAwait(false);
                using var cf = await frames.CaptureAsync(ct).ConfigureAwait(false);
                if (cf is null || cf.Image.Empty() || wheelDetector.Detect(cf.Image, matchSlots: false).IsOpen) continue;
                var det = toolDetector.Detect(cf.Image);
                if (!det.TabVisible || hudReady?.Invoke(cf.Image) == false) continue;
                if (det.Tool == FishingToolType.Axe) return true;
                closed = true;
            }
            if (!closed) return false;
        }
        Log.Warning("NavV2 TreeEquipAxe failed to confirm Axe");
        return false;
    }

    public async Task<SwingResult> SwingAsync(Arrival stand, TreeStand treeStand, int swingNumber, CancellationToken ct)
    {
        if (frames is not null)
        {
            if (swingNumber == 1 && !await EnsureAxeEquippedAsync(ct).ConfigureAwait(false))
                return SwingResult.Interrupted;
            using var frame = await frames.CaptureAsync(ct).ConfigureAwait(false);
            if (frame is null || frame.Image.Empty() || hudReady?.Invoke(frame.Image) == false)
                return SwingResult.Interrupted;
            if (stamina is not null)
            {
                var sample = ObserveStamina(stamina, frame.Image);
                if (sample.Observation.IsNoFoodToast) return SwingResult.OutOfFood;
                if (sample.Observation.IsPouchEmptyIcon) return SwingResult.StaminaEmpty;
            }
        }

        if (_twin is not null && _ground is not null)
        {
            var state = _twin.Current.State;
            double bearing = NavMath.Bearing(treeStand.Tree.Trunk.Col - state.Col, treeStand.Tree.Trunk.Row - state.Row);
            double rel = NavMath.Wrap360(bearing - state.CameraYawDeg);
            var keys = Directions[(int)Math.Round(rel / 45.0) % 8];
            double dist = NavMath.Distance(treeStand.Tree.Trunk.Col - state.Col, treeStand.Tree.Trunk.Row - state.Row);
            bool first = swingNumber == 1 && !ReferenceEquals(_approached, stand);
            if (first || Math.Abs(NavMath.Wrap180(bearing - state.BodyYawDeg)) > 15)
            {
                if (!await _ground.ExecuteTurnPulseIfNeededAsync(keys, _profile.PulseMs, ct).ConfigureAwait(false))
                    await _ground.NudgeAsync(keys, 85, ct).ConfigureAwait(false);
                if (first && dist > 1.25)
                {
                    int closeMs = dist > 1.55
                        ? Math.Clamp((int)Math.Round((dist - 1.25) * 600.0 / _profile.Walk), 120, 520)
                        : 90;
                    await _ground.NudgeAsync(keys, closeMs, ct).ConfigureAwait(false);
                }
                _approached = stand;
                var pose = _twin.Current.State;
                Log.Information("NavV2 TreeApproach: tree={Id} keys={Keys} stepMs={StepMs} body={Yaw:F1} camera={Camera:F1} distanceCells={Distance:F2}",
                    treeStand.Tree.Id, keys, first && dist > 1.25 ? (dist > 1.55 ? "close" : "90") : "0", pose.BodyYawDeg, pose.CameraYawDeg,
                    NavMath.Distance(treeStand.Tree.Trunk.Col - pose.Col, treeStand.Tree.Trunk.Row - pose.Row));
            }
        }

        using var before = frames is null ? null : await CaptureBgrAsync(frames, ct).ConfigureAwait(false);
        if (frames is not null && before is null) return SwingResult.Interrupted;
        bool hadPickupPromptBefore = before is not null &&
            TreeSwingVision.IsSafePickupPrompt(before, PickupPrompt, readText, IgnoredPickupPrompts, out _);

        await input.HoldAsync(KeyMask.LeftMouse, TimeSpan.FromMilliseconds(75), ct).ConfigureAwait(false);
        await Task.Delay(1050, ct).ConfigureAwait(false);
        if (frames is null || before is null) return SwingResult.Hit;

        using var after = await frames.CaptureAsync(ct).ConfigureAwait(false);
        if (after is null || after.Image.Empty()) return SwingResult.Interrupted;
        if (HasEmptyToast(after.Image)) return SwingResult.StaminaEmpty;
        if (before.Rows != after.Image.Rows || before.Cols != after.Image.Cols) return SwingResult.Interrupted;

        using var afterBgr = after.Image.Channels() == 4
            ? after.Image.CvtColor(ColorConversionCodes.BGRA2BGR)
            : after.Image.Clone();
        var hit = TreeSwingVision.DetectChopHitFeedback(before, afterBgr);
        var drop = TreeSwingVision.DetectGroundDropDeltaDetailed(before, afterBgr);
        bool hasNewPickupPrompt = !hadPickupPromptBefore &&
            TreeSwingVision.IsSafePickupPrompt(afterBgr, PickupPrompt, readText, IgnoredPickupPrompts, out _);

        string? snapshotDir = Environment.GetEnvironmentVariable("BPP_TREE_SNAPSHOT_DIR");

        if (swingNumber == 1 && !hasNewPickupPrompt && !drop.DropDetected)
        {
            Log.Information(
                "NavV2 TreeSwing: tree={TreeId} swing={Swing} result=Reflected hit={Hit}(d={Diff:F2},f={Flash:F3}) drop={Drop}(blobs={Blobs},maxA={MaxA:F4},warm={Warm:F4}) newPrompt={NewPrompt}",
                treeStand.Tree.Id, swingNumber, hit.HitConfirmed, hit.MotionEnergy, hit.FlashRatio,
                drop.DropDetected, drop.CandidateBlobs, drop.MaxBlobAreaRatio, drop.WarmChangedRatio, hasNewPickupPrompt);
            TreeSwingVision.TrySaveVerificationSnapshot(snapshotDir, afterBgr, treeStand.Tree.Id, swingNumber, "REFLECTED", hit, drop, hasNewPickupPrompt);
            return SwingResult.Reflected;
        }

        Log.Information(
            "NavV2 TreeSwing: tree={TreeId} swing={Swing} result=Hit hit={Hit}(d={Diff:F2},f={Flash:F3}) drop={Drop}(blobs={Blobs},maxA={MaxA:F4},warm={Warm:F4}) newPrompt={NewPrompt}",
            treeStand.Tree.Id, swingNumber, hit.HitConfirmed, hit.MotionEnergy, hit.FlashRatio,
            drop.DropDetected, drop.CandidateBlobs, drop.MaxBlobAreaRatio, drop.WarmChangedRatio, hasNewPickupPrompt);
        TreeSwingVision.TrySaveVerificationSnapshot(snapshotDir, afterBgr, treeStand.Tree.Id, swingNumber, "HIT", hit, drop, hasNewPickupPrompt);
        return SwingResult.Hit;
    }

    private static async Task<Mat?> CaptureBgrAsync(ICaptureFrameSource source, CancellationToken ct)
    {
        using var frame = await source.CaptureAsync(ct).ConfigureAwait(false);
        if (frame is null || frame.Image.Empty()) return null;
        return frame.Image.Channels() == 4
            ? frame.Image.CvtColor(ColorConversionCodes.BGRA2BGR)
            : frame.Image.Clone();
    }

    private bool HasEmptyToast(Mat image)
    {
        if (readText is null) return false;
        using var roi = StaminaWarningDetector.TopToastRoi.CropView(image, out _);
        var text = readText(roi)?.Replace(" ", "");
        return text?.Contains("没有力气") == true || text?.Contains("力气不足") == true;
    }

    private StaminaSample ObserveStamina(StaminaGuardController guard, Mat image)
    {
        var sample = guard.Observe(hwnd, image);
        var warning = sample.Observation;
        if (!warning.IsNoFoodToast && !warning.IsPouchEmptyIcon && HasEmptyToast(image))
            sample = sample with { Observation = warning with { IsPouchEmptyIcon = true } };
        return sample;
    }

    public async Task<bool> RecoverStaminaAsync(CancellationToken ct)
    {
        if (stamina is null || frames is null) return false;
        long deadline = Environment.TickCount64 + 45_000;
        int attempts = 0;
        Func<IntPtr, bool> tapOverride = _ => TryTapStaminaKey(input, ct);
        while (Environment.TickCount64 < deadline)
        {
            using (var frame = await frames.CaptureAsync(ct).ConfigureAwait(false))
            {
                if (frame is null || frame.Image.Empty()) return false;
                bool ready = hudReady?.Invoke(frame.Image) != false;
                var sample = ObserveStamina(stamina, frame.Image);
                var state = ready
                    ? stamina.Evaluate("navigation-tree", sample, attempts < 2, ct, tapOverride: tapOverride)
                    : stamina.SuspendConfirmation();
                if (state == StaminaGuardResult.OutOfFoodAbort || sample.Observation.IsNoFoodToast) return false;
                if (!ready && attempts == 0) return false;
                if (ready && state == StaminaGuardResult.Ready) return !sample.Observation.IsPouchEmptyIcon;
                if (state == StaminaGuardResult.EatSubmitted)
                {
                    Log.Information("NavV2 TreeStamina: Z submitted via owned input session");
                    attempts++;
                    if (attempts == 2) deadline = Math.Min(deadline, Environment.TickCount64 + 3000);
                }
            }
            await Task.Delay(StaminaSampler.IntervalMs, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static bool TryTapStaminaKey(INavInput navInput, CancellationToken ct)
    {
        try
        {
            navInput.HoldAsync(KeyMask.Z, TimeSpan.FromMilliseconds(100), ct).GetAwaiter().GetResult();
            Log.Information("NavV2 Tree stamina Z submitted via owned input session");
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "NavV2 Tree stamina Z submission failed");
            return false;
        }
    }

    public async Task<PickupResult> CollectAtAsync(Arrival stand, TreeStand treeStand, CancellationToken ct)
    {
        int holds = 0;
        PickupResult Finish(PickupResult result)
        {
            Log.Information("NavV2 TreePickup: tree={TreeId} result={Result} holds={Holds} holdMs=650", treeStand.Tree.Id, result, holds);
            return result;
        }

        var hold = TimeSpan.FromMilliseconds(650);
        if (frames is null || readText is null)
        {
            await input.HoldAsync(KeyMask.F, hold, ct).ConfigureAwait(false);
            holds++;
            return Finish(PickupResult.Clean);
        }

        int empty = 0;
        for (int i = 0; i < 6; i++)
        {
            bool isPickupPrompt;
            string? text;
            using (var frame = await frames.CaptureAsync(ct).ConfigureAwait(false))
            {
                if (frame is null || frame.Image.Empty() || hudReady?.Invoke(frame.Image) == false)
                    return Finish(PickupResult.Interrupted);
                isPickupPrompt = TreeSwingVision.IsSafePickupPrompt(
                    frame.Image, PickupPrompt, readText, IgnoredPickupPrompts, out text);
            }
            if (isPickupPrompt)
            {
                empty = 0;
                Log.Information("NavV2 TreePickupPrompt: tree={TreeId} text={Text}", treeStand.Tree.Id, text);
                await input.HoldAsync(KeyMask.F, hold, ct).ConfigureAwait(false);
                holds++;
                await Task.Delay(280, ct).ConfigureAwait(false);
            }
            else if (++empty >= 3) return Finish(holds == 0 ? PickupResult.NoPrompt : PickupResult.Clean);
        }
        return Finish(PickupResult.Partial);
    }
}
