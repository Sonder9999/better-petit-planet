using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed partial class KeyInputTransports
{
    private readonly InputOwner _mouseOwner = new("MusicMouse");
    public IReadOnlyList<MusicInputResult> Submit(IReadOnlyList<MusicKeyCommand> commands, IntPtr target, MusicInputMode mode)
    {
        if (commands.Count == 0) return [];
        if (mode == MusicInputMode.Mouse) return commands.Select(c => SubmitMouse(c, target)).ToArray();
        // Preserve a contiguous prefix; rejecting a Down never submits a later suffix.
        int allowed = 0;
        while (allowed < commands.Count && (!commands[allowed].IsDown || _keyboardNative.IsTargetForeground(target))) allowed++;
        var results = commands.Select(c => new MusicInputResult(c, false, "游戏未处于前台，已阻止自动输入。")).ToArray();
        if (allowed == 0) return results;
        var submission = _keyboardNative.Send(commands.Take(allowed).ToArray());
        for (int i = 0; i < allowed; i++)
        {
            bool success = i < submission.SubmittedCount;
            var receipt = submission.Receipts?.ElementAtOrDefault(i);
            bool deferred = !success && (submission.DeferredByPhysicalHold || receipt?.Status is InputLeaseStatus.DeferredHeld or InputLeaseStatus.DeferredUnknown);
            results[i] = new(commands[i], success, success || deferred ? null : $"Input {receipt?.Status}: {submission.ErrorCode}.", deferred, receipt);
        }
        return results;
    }
    private static bool IsTargetForeground(IntPtr target)
    {
        if (target == IntPtr.Zero) return false;
        var foreground = User32.GetForegroundWindow();
        return (IntPtr)foreground == target || (IntPtr)User32.GetAncestor(foreground, User32.GetAncestorFlag.GA_ROOT) == target;
    }
    private static (Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> Sender, InputRoute Route)? CreateMouseSender(
        IntPtr target, int x, int y, bool restore)
    {
        if (!IsTargetForeground(target) || HardwareInputSimulator.IsClosing) return null;
        var identity = HardwareInputSimulator.GetWindowIdentity(target);
        if (identity == null) return null;
        POINT? original = restore && User32.GetCursorPos(out var point) ? point : null;
        OwnedKeySubmission Sender(IReadOnlyList<OwnedKeyCommand> commands)
        {
            uint sent = 0;
            foreach (var command in commands)
            {
                if (!HardwareInputSimulator.IsOriginalWindow(identity)) return new(sent, 1400);
                if (command.IsDown)
                {
                    if (HardwareInputSimulator.IsClosing || !IsTargetForeground(target)) return new(sent, 5);
                    var screen = new POINT(x, y);
                    if (!User32.ClientToScreen(target, ref screen) || !User32.SetCursorPos(screen.X, screen.Y)) return new(sent, 31);
                }
                if (!User32.PostMessage(target, command.IsDown ? (uint)User32.WindowMessage.WM_LBUTTONDOWN : (uint)User32.WindowMessage.WM_LBUTTONUP,
                    command.IsDown ? (IntPtr)1 : IntPtr.Zero, (IntPtr)((y << 16) | (x & 0xffff)))) return new(sent, 31);
                sent++;
                if (!command.IsDown && original is { } p && !HardwareInputSimulator.IsClosing && IsTargetForeground(target)) User32.SetCursorPos(p.X, p.Y);
            }
            return new(sent, 0);
        }
        return (Sender, new("mouse-postmessage", identity));
    }
    private MusicInputResult SubmitMouse(MusicKeyCommand command, IntPtr target)
    {
        if (!command.IsDown && command.LeaseId != 0 && HardwareInputSimulator.GetReceipt(_mouseOwner, command.LeaseId) is { } prior)
            return new(command, true, Receipt: prior with { Status = InputLeaseStatus.DischargedByPriorReceipt });
        (Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> Sender, InputRoute Route)? route = null;
        if (command.IsDown)
        {
            if (!User32.GetClientRect(target, out var rect) || !_coordinateService.TryGetNoteCoordinate(command.Note.Key, rect.Width, rect.Height, out int x, out int y))
                return new(command, false, "鼠标输入目标不可用。");
            route = CreateMouseSender(target, x, y, _configService?.Config.Music.RestoreMouseAfterClick == true);
            if (route == null) return new(command, false, "鼠标输入目标不可用。");
        }
        // Up ignores this placeholder sender: Registry always uses the exact lease's captured route.
        var submission = HardwareInputSimulator.SubmitRoutedBatch(_mouseOwner,
            [new(0, 1, command.IsDown, LeaseId: command.LeaseId, Device: "mouse")], route?.Sender ?? (_ => new(0, 31)), route?.Route ?? new("mouse-original"));
        var receipt = submission.Receipts?.FirstOrDefault();
        return new(command, submission.SubmittedCount == 1, submission.SubmittedCount == 1 ? null : $"鼠标输入: {receipt?.Status}", Receipt: receipt);
    }
}
