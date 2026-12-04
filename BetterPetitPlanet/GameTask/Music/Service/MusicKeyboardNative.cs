using System;
using System.Collections.Generic;
using System.Linq;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed record MusicNativeSubmission(uint SubmittedCount, int ErrorCode, bool DeferredByPhysicalHold = false,
    IReadOnlyList<InputLeaseReceipt>? Receipts = null);
public interface IMusicKeyboardNative
{
    bool IsTargetForeground(IntPtr target);
    MusicNativeSubmission Send(IReadOnlyList<MusicKeyCommand> commands);
    int ReleaseOwnedKeys() => 0;
    InputLeaseReceipt? GetReceipt(long leaseId) => null;
    void AcknowledgeReceipt(long leaseId) { }
    void RestartRelease(long leaseId) { }
    void ConfigureReleasePolicy(MusicPlaybackOptions options) { }
    void FreezeAdmission() { }
}
internal sealed class MusicKeyboardNative(InputOwner? owner = null) : IMusicKeyboardNative
{
    private readonly InputOwner _owner = owner ?? HardwareInputSimulator.MusicOwner;
    public bool IsTargetForeground(IntPtr target)
    {
        if (target == IntPtr.Zero) return false;
        var foreground = User32.GetForegroundWindow();
        return (IntPtr)foreground == target || (IntPtr)User32.GetAncestor(foreground, User32.GetAncestorFlag.GA_ROOT) == target;
    }
    public MusicNativeSubmission Send(IReadOnlyList<MusicKeyCommand> commands)
    {
        var owned = commands.Select(c => new OwnedKeyCommand(HardwareInputSimulator.GetScancode(c.Note.Key),
            HardwareInputSimulator.GetVirtualKey(c.Note.Key), c.IsDown, LeaseId: c.LeaseId)).ToArray();
        var result = HardwareInputSimulator.SubmitOwnedBatch(_owner, owned);
        return new(result.SubmittedCount, result.ErrorCode, result.DeferredByPhysicalHold, result.Receipts);
    }
    public int ReleaseOwnedKeys() => HardwareInputSimulator.ReleaseOwnedKeys(_owner);
    public InputLeaseReceipt? GetReceipt(long leaseId) => HardwareInputSimulator.GetReceipt(_owner, leaseId);
    public void AcknowledgeReceipt(long leaseId) => HardwareInputSimulator.AcknowledgeReceipt(_owner, leaseId);
    public void RestartRelease(long leaseId) => HardwareInputSimulator.RestartRelease(_owner, leaseId);
    public void ConfigureReleasePolicy(MusicPlaybackOptions options) => HardwareInputSimulator.ConfigureReleasePolicy(_owner, options.ReleaseRetryAttempts, options.ReleaseRetryIntervalMs);
    public void FreezeAdmission() => _owner.CloseAdmission();
}
