using System;
using System.Collections.Generic;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Model;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed record MusicKeyCommand(PerformanceEvent Note, bool IsDown, long LeaseId = 0);
public sealed record MusicInputResult(MusicKeyCommand Command, bool Submitted, string? Error = null,
    bool DeferredByPhysicalHold = false, InputLeaseReceipt? Receipt = null);

public interface IMusicInputTransport
{
    IReadOnlyList<MusicInputResult> Submit(IReadOnlyList<MusicKeyCommand> commands, IntPtr target, MusicInputMode mode);
    InputLeaseReceipt? GetReceipt(long leaseId) => null;
    void AcknowledgeReceipt(long leaseId) { }
    void RestartRelease(long leaseId) { }
    void ConfigureReleasePolicy(MusicPlaybackOptions options) { }
    void FreezeAdmission() { }
}
