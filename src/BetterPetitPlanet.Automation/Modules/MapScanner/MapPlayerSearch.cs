using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public sealed record MapPlayerStep(GameAction? Pan = null, int HoldMs = 0, int ZoomClicks = 0,
    bool Finished = false, MapPlayerDetection? Best = null);

// One search per run. Observe also supports callers that supply their own settled frames.
public sealed class MapPlayerSearch(VisionThresholds? thresholds = null, NameplateColor color = NameplateColor.White)
{
    private static readonly GameAction[] Sweep =
    [
        GameAction.MoveLeft, GameAction.MoveForward, GameAction.MoveRight, GameAction.MoveRight,
        GameAction.MoveBackward, GameAction.MoveBackward, GameAction.MoveLeft, GameAction.MoveLeft,
        GameAction.MoveLeft, GameAction.MoveForward, GameAction.MoveForward, GameAction.MoveForward,
        GameAction.MoveRight, GameAction.MoveRight, GameAction.MoveRight, GameAction.MoveRight
    ];

    public async Task<MapPlayerDetection?> LocateAsync(IMapUiPrimitives ui, CancellationToken stop,
        string? targetName = null, Func<Mat, Rect, string?>? readName = null)
    {
        await ui.EnsureMapOpenAsync(stop);
        await ui.EnsureRegionOverlayEnabledAsync(stop);
        await ui.EnsureMaxZoomAsync(stop);
        while (true)
        {
            using var frame = await ui.ReadMapAsync(stop);
            var step = Observe(frame, targetName, readName is null ? null : box => readName(frame, box));
            if (step.Finished) return step.Best;
            double drag = Math.Clamp(step.HoldMs / 360d, .06, .46);
            var (dx, dy) = step.Pan switch
            {
                GameAction.MoveLeft => (drag, 0d),
                GameAction.MoveRight => (-drag, 0d),
                GameAction.MoveForward => (0d, drag),
                GameAction.MoveBackward => (0d, -drag),
                _ => throw new InvalidOperationException("MapPlayerDirectionMissing")
            };
            await ui.DragAsync(dx, dy, stop);
        }
    }

    private int _steps, _pans, _reversals, _misses, _diagonals;
    private GameAction? _last;
    private MapPlayerDetection? _best;
    private int _hudRetries;
    private MapPlayerStep? _finished;

    public MapPlayerStep Observe(Mat frame, string? targetName = null, Func<Rect, string?>? readName = null)
    {
        var observation = MapPlayerLocator.Locate(frame, targetName, readName, thresholds: thresholds, color: color);
        if (observation.Primary is null && observation.FrameWidth > 0 && _hudRetries < 2)
        {
            // A clipped name may fail OCR or overlap the HUD mask. Use its arrow for movement only.
            var hint = MapPlayerLocator.Locate(frame, applyHUDMask: false, thresholds: thresholds, color: color);
            if (hint.Primary is { IsNearViewportEdge: true })
            {
                _hudRetries++;
                var step = Advance(hint);
                _best = null;
                if (step.Finished) return _finished = new(Finished: true);
                return step;
            }
        }
        return Advance(observation);
    }

    internal MapPlayerStep Advance(MapPlayerLocateFrameResult observation)
    {
        if (_finished is not null) return _finished;
        int w = observation.FrameWidth, h = observation.FrameHeight;
        if (w <= 0 || h <= 0 || ++_steps > 24) return Finish();
        double factor = w >= 2200 || h >= 1300 ? 1 : 1.45;
        _best = null;
        var hit = observation.Primary;
        if (hit is null)
        {
            if (_misses >= Sweep.Length) return Finish();
            _last = null;
            return new(Sweep[_misses++], 145);
        }

        _misses = 0;
        if (hit.WhiteArrow is { DirectionVec: var direction })
        {
            bool both = Math.Min(Math.Abs(direction.X), Math.Abs(direction.Y)) > .3;
            bool horizontal = both ? _diagonals++ % 2 == 0 : Math.Abs(direction.X) > Math.Abs(direction.Y);
            return Move(Axis(horizontal, direction.X, direction.Y), 135, 55);
        }
        double x = hit.PlayerPos.X / w - .5, y = hit.PlayerPos.Y / h - .42;
        // A detection belongs to this viewport only, never return coordinates from before a drag.
        _best = hit;
        bool blur = hit.OrangeArrow?.IsBlurred == true;
        double tx = blur ? .14 : .22, ty = blur ? .10 : .14;
        if (Math.Abs(x) <= tx && Math.Abs(y) <= ty && !hit.IsNearViewportEdge)
            return Finish();

        bool useX = Math.Abs(x) / tx >= Math.Abs(y) / ty;
        double error = Math.Abs(useX ? x : y);
        return Move(Axis(useX, x, y), Math.Clamp(error * 290, 38, 148));

        MapPlayerStep Move(GameAction action, double duration, int floor = 35)
        {
            if (++_pans > 9) return Finish();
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
