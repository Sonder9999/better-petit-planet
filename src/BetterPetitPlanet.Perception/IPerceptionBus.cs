using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.Perception;

public interface IPerceptionBus
{
    ValueTask<PerceptionSnapshot?> GetLatestSnapshotAsync(
        long afterFrameSeq, PerceptionMask mask, CancellationToken cancellationToken = default);

    ValueTask<PerceptionSnapshot> GetSnapshotAsync(
        CaptureFrameRef frame, PerceptionMask mask, CancellationToken cancellationToken = default);
}
