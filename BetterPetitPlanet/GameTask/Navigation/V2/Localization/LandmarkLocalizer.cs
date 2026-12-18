using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

public sealed record LandmarkObservation(
    GridPoint Point,
    int Layer,
    double? BodyYawDeg,
    double ErrorCells,
    double Score,
    int MatchedLandmarkCount,
    bool IsUnique);

public interface ILandmarkMatcher
{
    LandmarkObservation? Match(CapturedFrame frame, ImmutableArray<Anchor> landmarks, GridPoint? prior);
}

/// <summary>
/// Landmark-based position fix provider for fixed maps without M-map UI (e.g., Starlight Plaza).
/// Never presses M; requires unique landmark combination and bounded reprojection error.
/// </summary>
public sealed class LandmarkLocalizer : IPositionFixProvider
{
    private readonly ICaptureFrameSource _frames;
    private readonly ILandmarkMatcher _matcher;
    private readonly double _maxErrorCells;
    private readonly double _minScore;

    public LandmarkLocalizer(
        ICaptureFrameSource frames,
        ILandmarkMatcher matcher,
        double maxErrorCells = 1.0,
        double minScore = 0.75)
    {
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _matcher = matcher ?? throw new ArgumentNullException(nameof(matcher));
        _maxErrorCells = maxErrorCells;
        _minScore = minScore;
    }

    public async Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var landmarks = grid.Metadata.Landmarks;
        if (landmarks.IsDefaultOrEmpty)
            throw new LocalizationException(LocalizationFailure.LandmarkUnavailable, "Map metadata defines no calibrated landmarks.");

        using var frame = await _frames.CaptureAsync(ct).ConfigureAwait(false)
            ?? throw new LocalizationException(LocalizationFailure.LandmarkUnavailable, "Capture returned null frame.");

        var match = _matcher.Match(frame, landmarks, prior);
        if (match is null || !match.IsUnique || match.MatchedLandmarkCount <= 0 ||
            !double.IsFinite(match.ErrorCells) || match.ErrorCells < 0 || match.ErrorCells > _maxErrorCells ||
            !double.IsFinite(match.Score) || match.Score < _minScore)
        {
            throw new LocalizationException(LocalizationFailure.LandmarkUnavailable, "Landmark match unavailable or exceeded error threshold.", frame.FrameId);
        }

        CellId id;
        try
        {
            id = NavMath.Round(match.Point, match.Layer, grid.Metadata.Spec);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new LocalizationException(LocalizationFailure.OutOfBounds, "Landmark point out of grid bounds.", frame.FrameId);
        }

        if (!grid.TryGet(id, out var cell) || cell.Surface is Surface.Unknown or Surface.Blocked)
            throw new LocalizationException(LocalizationFailure.OutOfBounds, "Landmark point is not on a walkable cell.", frame.FrameId);

        return new PositionFix(
            grid.Metadata.Key,
            match.Point,
            match.Layer,
            cell.ElevationM,
            match.BodyYawDeg,
            match.ErrorCells,
            match.Score,
            frame.CaptureEndMs,
            frame.FrameId);
    }
}
