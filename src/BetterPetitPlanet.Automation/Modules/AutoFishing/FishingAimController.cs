using System.Drawing;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

internal sealed class FishingAimController(TimeProvider clock)
{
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
    private double _scaleX = 3600, _scaleY = 3000;
    private (ClientPoint Ring, int Dx, int Dy, double Distance)? _previousDrag;
    private int _edgeStalls;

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

    public (int Dx, int Dy) Steer(ClientPoint ring, FishingShadowObservation? shadows, long now)
    {
        if (_target is not { } target)
            return default;
        if (shadows is not null && shadows.Source.FrameSeq > _shadowSeq)
        {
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
            }
            _shadowSeq = shadows.Source.FrameSeq;
        }
        if (_lastDragAt is { } last && clock.GetElapsedTime(last, now).TotalMilliseconds < 55)
            return default;

        double errorX = Math.Clamp(target.X + Math.Clamp(_velocityX * 0.30, -0.04, 0.04), 0.05, 0.95) - ring.X;
        double errorY = Math.Clamp(target.Y + Math.Clamp(_velocityY * 0.30, -0.03, 0.03), 0.10, 0.85) - ring.Y;
        if (Math.Abs(errorX) <= 0.014 && Math.Abs(errorY) <= 0.014)
            return default;

        double dist = Math.Sqrt(errorX * errorX + errorY * errorY);
        double gain = dist > 0.12 ? 0.95 : dist > 0.06 ? 0.82 : 0.65;
        int maxDx = dist > 0.12 ? 240 : dist > 0.06 ? 180 : 110;
        int maxDy = dist > 0.12 ? 220 : dist > 0.06 ? 160 : 95;
        int dx = Math.Clamp((int)Math.Round(errorX * _scaleX * gain), -maxDx, maxDx);
        int dy = Math.Clamp((int)Math.Round(errorY * _scaleY * gain), -maxDy, maxDy);
        _previousDrag = (ring, dx, dy, dist);
        _lastDragAt = now;
        return (dx, dy);
    }

    public bool UpdateCalibration(ClientPoint ring, long capturedAt, long lastMoveAt)
    {
        if (_previousDrag is not { } drag || capturedAt <= lastMoveAt)
            return false;
        _previousDrag = null;
        double dx = ring.X - drag.Ring.X, dy = ring.Y - drag.Ring.Y;
        if (Math.Abs(drag.Dx) >= 20 && Math.Abs(dx) >= 0.008 && Math.Sign(drag.Dx) == Math.Sign(dx))
            _scaleX = _scaleX * 0.60 + Math.Clamp(drag.Dx / dx, 800, 12000) * 0.40;
        if (Math.Abs(drag.Dy) >= 16 && Math.Abs(dy) >= 0.008 && Math.Sign(drag.Dy) == Math.Sign(dy))
            _scaleY = _scaleY * 0.60 + Math.Clamp(drag.Dy / dy, 800, 12000) * 0.40;

        double moved = Math.Sqrt(dx * dx + dy * dy);
        if ((Math.Abs(drag.Dx) >= 24 || Math.Abs(drag.Dy) >= 18) && drag.Distance >= 0.045 && moved < 0.006)
            _edgeStalls++;
        else if (moved >= 0.010)
            _edgeStalls = 0;
        return _edgeStalls >= 3;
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
        _velocityX = _velocityY = 0;
        _scaleX = 3600;
        _scaleY = 3000;
        _shadowSeq = -1;
    }

    public void ResetEpisode()
    {
        ResetAim();
        _unreachable.Clear();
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
