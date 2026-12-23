using System.Drawing;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

internal sealed class FishingAimController(TimeProvider clock)
{
    private const double MinSteerScale = 800.0;
    private const double MaxSteerScale = 6200.0;
    private const int MaxSolidCenterSteps = 6;
    private const double SolidCenterToleranceNorm = 0.016;
    private const int SolidCenterTimeoutMs = 650;

    private static readonly AnchoredRect Viewport = new(0, 0, 1, 1, AnchorMode.Center16x9);
    private readonly List<(ClientPoint Target, long FailedAt)> _unreachable = [];
    private ClientPoint? _candidate;
    private ShadowType _candidateType;
    private int _confirmations;
    private long _shadowSeq = -1;
    private ClientPoint? _target;
    private ShadowType _targetType;
    private long? _targetAt;
    private double _velocityX, _velocityY;
    private long? _lastDragAt;
    private double _scaleX = 3800, _scaleY = 3200;
    private (ClientPoint Ring, int Dx, int Dy, double Distance)? _previousDrag;
    private int _edgeStalls;
    private int _solidMissingShadowStreak;
    private int _solidCenterSteps;
    private int _solidStallStreak;

    public ClientPoint? CurrentTarget => _target;

    public ShadowCandidate? ConfirmTarget(FishingShadowObservation? shadows, FishingShadowPreference preference, long now,
        Func<double, double, bool>? targetFilter = null)
    {
        _unreachable.RemoveAll(target => clock.GetElapsedTime(target.FailedAt, now).TotalSeconds >= 30);
        if (shadows is null || shadows.Source.FrameSeq < _shadowSeq)
            return null;

        var viewport = CoordinateMapper.ToClientPixels(Viewport, shadows.Source.ClientScreenRect.Size);
        var client = shadows.Source.ClientScreenRect.Size;
        var selected = shadows.Candidates.Where(candidate => candidate.Center.IsValid &&
            (preference != FishingShadowPreference.GoldenOnly || candidate.Type == ShadowType.GoldenShadow) &&
            WithinCastRange(ToViewport(candidate.Center, client, viewport)) &&
            (targetFilter is null || targetFilter(candidate.Center.X, candidate.Center.Y)) &&
            !_unreachable.Any(target => DistanceSquared(target.Target, candidate.Center) <= 0.09 * 0.09))
            .OrderByDescending(candidate => Preferred(candidate.Type, preference))
            .ThenByDescending(candidate => candidate.Score)
            .FirstOrDefault();
        if (selected.Type == ShadowType.None)
        {
            _confirmations = 0;
            _candidate = null;
            return null;
        }

        if (shadows.Source.FrameSeq > _shadowSeq)
        {
            bool same = _candidateType == selected.Type && _candidate is { } candidate &&
                DistanceSquared(candidate, selected.Center) <= 0.075 * 0.075;
            _confirmations = same ? Math.Min(2, _confirmations + 1) : 1;
            _candidate = selected.Center;
            _candidateType = selected.Type;
            _shadowSeq = shadows.Source.FrameSeq;
        }
        return _confirmations >= 2 ? selected : null;
    }

    public void Start(ShadowCandidate target)
    {
        ResetAim();
        _target = target.Center;
        _targetType = target.Type;
    }

    public (int Dx, int Dy) Steer(ClientPoint ring, FishingShadowObservation? shadows, long now,
        Func<double, double, bool>? targetFilter = null)
    {
        if (_target is not { } target)
            return default;
        target = UpdateOrReacquireTarget(ring, shadows, now, targetFilter, out _) ?? target;
        if (_lastDragAt is { } last && clock.GetElapsedTime(last, now).TotalMilliseconds < 75)
            return default;

        double errorX = Math.Clamp(target.X + Math.Clamp(_velocityX * 0.25, -0.035, 0.035), 0.05, 0.95) - ring.X;
        double errorY = Math.Clamp(target.Y + Math.Clamp(_velocityY * 0.25, -0.025, 0.025), 0.10, 0.85) - ring.Y;
        if (Math.Abs(errorX) <= 0.014 && Math.Abs(errorY) <= 0.014)
            return default;

        double dist = Math.Sqrt(errorX * errorX + errorY * errorY);
        double gain = dist > 0.14 ? 0.72 : dist > 0.07 ? 0.65 : 0.55;
        int maxDx = dist > 0.14 ? 680 : dist > 0.07 ? 380 : 220;
        int maxDy = dist > 0.14 ? 500 : dist > 0.07 ? 290 : 170;
        int dx = Math.Clamp((int)Math.Round(errorX * _scaleX * gain), -maxDx, maxDx);
        int dy = Math.Clamp((int)Math.Round(errorY * _scaleY * gain), -maxDy, maxDy);
        _previousDrag = (ring, dx, dy, dist);
        _lastDragAt = now;
        return (dx, dy);
    }

    public bool TryRefineSolidCenter(ClientPoint ring, FishingShadowObservation? shadows, long now, long firstSolidAt,
        bool isPatrol, Func<double, double, bool>? targetFilter, out (int Dx, int Dy) move)
    {
        move = default;
        if (_solidStallStreak >= 2 || _solidCenterSteps >= MaxSolidCenterSteps ||
            clock.GetElapsedTime(firstSolidAt, now).TotalMilliseconds >= SolidCenterTimeoutMs)
            return false;

        var target = UpdateOrReacquireTarget(ring, shadows, now, targetFilter, out bool liveOnThisFrame);
        if (liveOnThisFrame)
            _solidMissingShadowStreak = 0;
        else
            _solidMissingShadowStreak++;

        // Allow at most one gentle nudge using a freshly tracked target if the bright solid ring
        // briefly occludes the fish shadow; if occluded 2+ frames, release and cast immediately.
        bool usable = target.HasValue && (liveOnThisFrame ||
            (_solidMissingShadowStreak == 1 && _targetAt is { } lastUpd &&
             clock.GetElapsedTime(lastUpd, now).TotalMilliseconds <= 250));
        if (!usable || target is not { } tn)
            return false;

        double leadX = liveOnThisFrame ? Math.Clamp(_velocityX * 0.18, -0.025, 0.025) : 0.0;
        double leadY = liveOnThisFrame ? Math.Clamp(_velocityY * 0.18, -0.020, 0.020) : 0.0;
        double errX = Math.Clamp(tn.X + leadX, 0.05, 0.95) - ring.X;
        double errY = Math.Clamp(tn.Y + leadY, 0.10, 0.85) - ring.Y;
        double dist = Math.Sqrt(errX * errX + errY * errY);
        if (dist <= SolidCenterToleranceNorm)
            return false;

        int fineCooldownMs = isPatrol ? 55 : 70;
        if (_lastDragAt is null || clock.GetElapsedTime(_lastDragAt.Value, now).TotalMilliseconds >= fineCooldownMs)
        {
            const double fineGain = 0.62;
            int maxDx = isPatrol ? 240 : 110;
            int maxDy = isPatrol ? 180 : 85;
            int dx = Math.Clamp((int)Math.Round(errX * _scaleX * fineGain), -maxDx, maxDx);
            int dy = Math.Clamp((int)Math.Round(errY * _scaleY * fineGain), -maxDy, maxDy);
            if (dx == 0 && Math.Abs(errX) > SolidCenterToleranceNorm * 0.5)
                dx = errX > 0 ? 12 : -12;
            if (dy == 0 && Math.Abs(errY) > SolidCenterToleranceNorm * 0.5)
                dy = errY > 0 ? 12 : -12;
            if (dx != 0 || dy != 0)
            {
                _previousDrag = (ring, dx, dy, dist);
                _lastDragAt = now;
                _solidCenterSteps++;
                move = (dx, dy);
            }
        }
        return true;
    }

    public bool UpdateCalibration(ClientPoint ring, long capturedAt, long lastMoveAt, bool trackSolidStall = false)
    {
        if (_previousDrag is not { } drag || capturedAt <= lastMoveAt)
            return false;
        _previousDrag = null;
        double dx = ring.X - drag.Ring.X, dy = ring.Y - drag.Ring.Y;
        if (Math.Abs(drag.Dx) >= 24 && Math.Abs(dx) >= 0.015 && Math.Sign(drag.Dx) == Math.Sign(dx))
            _scaleX = _scaleX * 0.80 + Math.Clamp(drag.Dx / dx, MinSteerScale, MaxSteerScale) * 0.20;
        if (Math.Abs(drag.Dy) >= 20 && Math.Abs(dy) >= 0.015 && Math.Sign(drag.Dy) == Math.Sign(dy))
            _scaleY = _scaleY * 0.80 + Math.Clamp(drag.Dy / dy, MinSteerScale, MaxSteerScale) * 0.20;

        double moved = Math.Sqrt(dx * dx + dy * dy);
        bool significant = Math.Abs(drag.Dx) >= 24 || Math.Abs(drag.Dy) >= 18;
        if (trackSolidStall)
            _solidStallStreak = (significant && moved < 0.004) ? _solidStallStreak + 1 : 0;

        if (significant && drag.Distance >= 0.045 && moved < 0.006)
            _edgeStalls++;
        else if (moved >= 0.010)
            _edgeStalls = 0;
        return _edgeStalls >= 3;
    }

    public void ResetSolidCenter()
    {
        _solidMissingShadowStreak = 0;
        _solidCenterSteps = 0;
        _solidStallStreak = 0;
    }

    public void RejectTarget(long now)
    {
        if (_target is { } target)
            _unreachable.Add((target, now));
    }

    public void ResetAim()
    {
        _candidate = _target = null;
        _targetAt = _lastDragAt = null;
        _previousDrag = null;
        _confirmations = _edgeStalls = 0;
        ResetSolidCenter();
        _velocityX = _velocityY = 0;
        _scaleX = 3800;
        _scaleY = 3200;
        _shadowSeq = -1;
    }

    public void ResetEpisode()
    {
        ResetAim();
        _unreachable.Clear();
    }

    private ClientPoint? UpdateOrReacquireTarget(ClientPoint ring, FishingShadowObservation? shadows, long now,
        Func<double, double, bool>? targetFilter, out bool liveOnThisFrame)
    {
        liveOnThisFrame = false;
        if (_target is not { } target)
            return null;
        if (shadows is null || shadows.Source.FrameSeq <= _shadowSeq)
            return target;

        double radius = _targetAt.HasValue ? 0.16 : 0.28;
        ShadowCandidate best = default;
        double bestDistSq = double.PositiveInfinity;
        foreach (var candidate in shadows.Candidates)
        {
            if (candidate.Type != _targetType)
                continue;
            double distSq = DistanceSquared(candidate.Center, target);
            if (distSq >= radius * radius)
                continue;
            if (_targetAt is not null && DistanceSquared(candidate.Center, ring) < 0.045 * 0.045 &&
                distSq > 0.06 * 0.06)
                continue;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = candidate;
            }
        }

        if (best.Type != ShadowType.None)
        {
            double dt = _targetAt is { } previous ? clock.GetElapsedTime(previous, shadows.Source.CapturedTimestamp).TotalSeconds : 0;
            if (dt is >= 0.04 and <= 0.60 && DistanceSquared(best.Center, target) <= 0.25 * 0.25 * dt * dt)
            {
                _velocityX = _velocityX * 0.55 + (best.Center.X - target.X) / dt * 0.45;
                _velocityY = _velocityY * 0.55 + (best.Center.Y - target.Y) / dt * 0.45;
            }
            _targetAt = shadows.Source.CapturedTimestamp;
            _target = target = best.Center;
            liveOnThisFrame = true;
            _shadowSeq = shadows.Source.FrameSeq;
            return target;
        }

        // Re-acquire a live fish shadow if the previously locked point went stale (fish swam away or
        // aiming camera panned beyond local tracking radius) instead of stalling on empty water.
        double staleMs = _targetAt is { } lastUpd ? clock.GetElapsedTime(lastUpd, now).TotalMilliseconds : double.MaxValue;
        bool ringParkedAtGhost = Math.Abs(ring.X - target.X) <= 0.025 && Math.Abs(ring.Y - target.Y) <= 0.025;
        if (staleMs >= (ringParkedAtGhost ? 150 : 280))
        {
            double reacquireRadius = targetFilter is null ? 0.38 : 0.22;
            double bestReacquireSq = reacquireRadius * reacquireRadius;
            ShadowCandidate reacquired = default;
            foreach (var candidate in shadows.Candidates)
            {
                if (!candidate.Center.IsValid)
                    continue;
                if (candidate.Center.X is < 0.08 or > 0.92 || candidate.Center.Y is < 0.08 or > 0.78)
                    continue;
                if (targetFilter is not null && (!targetFilter(candidate.Center.X, candidate.Center.Y) || Math.Abs(candidate.Center.X - target.X) > 0.22))
                    continue;
                if (_unreachable.Any(u => DistanceSquared(u.Target, candidate.Center) <= 0.09 * 0.09))
                    continue;
                double d2 = DistanceSquared(candidate.Center, ring);
                if (d2 < bestReacquireSq)
                {
                    bestReacquireSq = d2;
                    reacquired = candidate;
                }
            }
            if (reacquired.Type != ShadowType.None)
            {
                _target = target = reacquired.Center;
                _targetType = reacquired.Type;
                _targetAt = shadows.Source.CapturedTimestamp;
                _velocityX = _velocityY = 0;
                liveOnThisFrame = true;
            }
        }

        _shadowSeq = shadows.Source.FrameSeq;
        return target;
    }

    private static bool WithinCastRange(ClientPoint point) =>
        point.Y is >= 0.14 and <= 0.72 && DistanceSquared(point, new(0.50, 0.75)) <= 0.62 * 0.62;

    private static ClientPoint ToViewport(ClientPoint point, Size client, Rectangle viewport) =>
        new((point.X * (client.Width - 1) - viewport.X) / viewport.Width,
            (point.Y * (client.Height - 1) - viewport.Y) / viewport.Height);

    private static bool Preferred(ShadowType type, FishingShadowPreference preference) =>
        type == (preference == FishingShadowPreference.FiveFishFirst ? ShadowType.FiveFishSchool : ShadowType.GoldenShadow);

    private static double DistanceSquared(ClientPoint a, ClientPoint b) =>
        (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
}
