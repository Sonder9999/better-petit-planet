using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public sealed record MapPlayerStep(GameAction? Pan = null, int HoldMs = 0, int ZoomClicks = 0,
    bool Finished = false, MapPlayerDetection? Best = null);

// Feed one settled frame after each recommended move. No capture, input or timing side effects.
public sealed class MapPlayerSearch(VisionThresholds? thresholds = null)
{
    private bool _zoomed;
    private int _steps, _pans, _reversals, _misses, _diagonals;
    private GameAction? _last;
    private MapPlayerDetection? _best;
    private double _distance = double.MaxValue;
    private MapPlayerStep? _finished;

    public MapPlayerStep Observe(Mat frame, string? targetName = null, Func<Rect, string?>? readName = null) =>
        Advance(MapPlayerLocator.Locate(frame, targetName, readName, thresholds: thresholds));

    internal MapPlayerStep Advance(MapPlayerLocateFrameResult observation)
    {
        if (_finished is not null) return _finished;
        int w = observation.FrameWidth, h = observation.FrameHeight;
        if (w <= 0 || h <= 0 || ++_steps > 24) return Finish();
        double factor = w >= 2200 || h >= 1300 ? 1 : 1.45;
        var hit = observation.Primary;
        if (hit is null)
        {
            if (++_misses > 3 || (_zoomed && _best is not null)) return Finish();
            return Move(_last ?? GameAction.MoveBackward, _zoomed ? 65 : 175);
        }

        _misses = 0;
        if (hit.WhiteArrow is { DirectionVec: var direction })
        {
            bool both = Math.Min(Math.Abs(direction.X), Math.Abs(direction.Y)) > .3;
            bool horizontal = both ? _diagonals++ % 2 == 0 : Math.Abs(direction.X) > Math.Abs(direction.Y);
            return Move(Axis(horizontal, direction.X, direction.Y), _zoomed ? 135 : 240, 55);
        }
        double x = hit.PlayerPos.X / w - .5, y = hit.PlayerPos.Y / h - .42;
        double distance = double.Hypot(x, y);
        if (distance < _distance)
        {
            _distance = distance;
            _best = hit;
        }
        bool blur = hit.OrangeArrow?.IsBlurred == true;
        double tolerance = _zoomed ? 1.18 : 1;
        double tx = (blur ? .14 : .22) * tolerance, ty = (blur ? .10 : .14) * tolerance;
        if (Math.Abs(x) <= tx && Math.Abs(y) <= ty)
        {
            if (_zoomed) return Finish();
            _zoomed = true;
            _last = null;
            _best = null;
            _distance = double.MaxValue;
            _pans = _reversals = 0;
            return new(ZoomClicks: 8);
        }

        bool useX = Math.Abs(x) / tx >= Math.Abs(y) / ty;
        double error = Math.Abs(useX ? x : y);
        return Move(Axis(useX, x, y), _zoomed ? Math.Clamp(error * 145, 38, 105) : Math.Clamp(error * 340, 65, 240));

        MapPlayerStep Move(GameAction action, double duration, int floor = 35)
        {
            if (_zoomed && ++_pans > 4) return Finish();
            if (_last is { } previous && action != previous && IsHorizontal(action) == IsHorizontal(previous))
            {
                if (++_reversals >= 2) return Finish();
                duration *= .52;
            }
            _last = action;
            return new(action, Math.Max(floor, (int)Math.Round(duration * factor)));
        }

        MapPlayerStep Finish() => _finished = new(Finished: true, Best: _best);
    }

    private static bool IsHorizontal(GameAction action) => action is GameAction.MoveLeft or GameAction.MoveRight;
    private static GameAction Axis(bool horizontal, double dx, double dy) => horizontal
        ? dx < 0 ? GameAction.MoveLeft : GameAction.MoveRight
        : dy < 0 ? GameAction.MoveForward : GameAction.MoveBackward;
}
