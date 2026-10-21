using System;
using System.Collections.Generic;
using System.Linq;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed record MusicNativeSubmission(uint SubmittedCount, int ErrorCode, bool DeferredByPhysicalHold = false);

/// <summary>Native boundary for music-owned commands; tests never touch desktop input.</summary>
public interface IMusicKeyboardNative
{
    bool IsTargetForeground(IntPtr target);
    MusicNativeSubmission Send(IReadOnlyList<MusicKeyCommand> commands);
    void ReleaseOwnedKeys() { }
}

internal sealed class MusicKeyboardNative : IMusicKeyboardNative
{
    public bool IsTargetForeground(IntPtr target)
    {
        if (target == IntPtr.Zero) return false;
        var foreground = User32.GetForegroundWindow();
        return (IntPtr)foreground == target ||
            (IntPtr)User32.GetAncestor(foreground, User32.GetAncestorFlag.GA_ROOT) == target;
    }

    public MusicNativeSubmission Send(IReadOnlyList<MusicKeyCommand> commands)
    {
        var ownedCommands = commands.Select(command => new OwnedKeyCommand(
            HardwareInputSimulator.GetScancode(command.Note.Key),
            HardwareInputSimulator.GetVirtualKey(command.Note.Key), command.IsDown)).ToArray();
        var submission = HardwareInputSimulator.SubmitOwnedBatch(HardwareInputSimulator.MusicOwner, ownedCommands);
        return new(submission.SubmittedCount, submission.ErrorCode, submission.DeferredByPhysicalHold);
    }

    public void ReleaseOwnedKeys() => HardwareInputSimulator.ReleaseOwnedKeys(HardwareInputSimulator.MusicOwner);
}
