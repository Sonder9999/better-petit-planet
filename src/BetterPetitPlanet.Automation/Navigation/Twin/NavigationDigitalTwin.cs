using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Navigation.Twin;

/// <summary>Serialized receipt stream. Only the per-reader display queue may discard old frames.</summary>
public sealed class NavigationDigitalTwin : INavigationDigitalTwin
{
    private readonly record struct Cursor(TwinFrame Frame, long Since, double InitialBody,
        bool World, double JumpLength = 0, double JumpYaw = 0);

    private readonly List<(MotionEvent Event, Cursor After)> _history = [];
    private readonly HashSet<Channel<TwinFrame>> _readers = [];
    private readonly INavGridProvider _grid;
    private readonly MotionModel _model;
    private readonly int _capacity;
    private Cursor _baseline;

    private Cursor Latest => _history.Count == 0 ? _baseline : _history[^1].After;
    public TwinFrame Current { get { lock (_history) return Latest.Frame; } }

    public NavigationDigitalTwin(INavGridProvider grid, MotionProfile profile, TwinFrame initial, int capacity = 256)
    {
        if (capacity < 1 || initial.State.ActiveKeys != KeyMask.None || initial.State.SpeedMps != 0)
            throw new ArgumentException("A stationary baseline and positive history capacity are required.");
        _grid = grid;
        _capacity = capacity;
        _model = new(profile, grid.Metadata.Spec.MetersPerCell);
        var state = MotionModel.Rotate(initial.State, 0);
        if (!initial.PositionValid)
            state = state with { Col = double.NaN, Row = double.NaN, ElevationM = double.NaN };
        else
            ValidateSite(new(state.Col, state.Row), state.Layer, state.ElevationM);
        if (initial.BodyKnown && !double.IsFinite(state.BodyYawDeg)) throw new ArgumentException("Invalid body angle.");
        _baseline = new(initial with { State = state }, initial.MonoMs, state.BodyYawDeg, true);
    }

    public TwinFrame Apply(MotionEvent input)
    {
        lock (_history)
        {
            var cursor = Latest;
            var frame = cursor.Frame;
            if (input.Seq != frame.Seq + 1 || input.MonoMs < frame.MonoMs ||
                input.OverlayVersion is long version && version != frame.OverlayVersion ||
                !Enum.IsDefined(input.Kind) || !Enum.IsDefined(input.Mode) ||
                !double.IsFinite(input.ForwardM) || !double.IsFinite(input.LateralM))
                throw new InvalidOperationException("Discontinuous or invalid motion receipt.");
            var next = Advance(cursor, input);
            if (input.Kind == MotionEventKind.Reset)
            {
                _history.Clear();
                _baseline = next;
            }
            else
            {
                _history.Add((input, next));
                if (_history.Count > _capacity)
                {
                    _baseline = _history[0].After;
                    _history.RemoveAt(0);
                }
            }
            return Publish(next.Frame);
        }
    }

    public TwinFrame Correct(PositionFix fix)
    {
        lock (_history)
        {
            if (fix.Map != _grid.Metadata.Key || fix.CapturedMs < _baseline.Frame.MonoMs ||
                fix.CapturedMs > Latest.Frame.MonoMs || !double.IsFinite(fix.ErrorCells) || fix.ErrorCells < 0 ||
                !double.IsFinite(fix.Score) || string.IsNullOrWhiteSpace(fix.EvidenceId) ||
                fix.BodyYawDeg is double body && !double.IsFinite(body))
                throw new InvalidOperationException("Stale or invalid fix.");
            int cut = _history.FindLastIndex(item => item.Event.MonoMs <= fix.CapturedMs);
            var cursor = cut < 0 ? _baseline : _history[cut].After;
            cursor = Integrate(cursor, fix.CapturedMs);
            var frame = cursor.Frame;
            if (cursor.JumpLength > 0 || !frame.PositionValid && fix.Layer is null)
                throw new InvalidOperationException("Unknown landing or layer.");
            int layer = fix.Layer ?? frame.State.Layer;
            var cell = ValidateSite(fix.Point, layer, fix.ElevationM);
            if (!fix.Layer.HasValue && _grid.At(cell.Id.Col, cell.Id.Row).Length != 1)
                throw new InvalidOperationException("Ambiguous layer.");
            var state = frame.State with
            {
                Col = fix.Point.Col,
                Row = fix.Point.Row,
                Layer = layer,
                ElevationM = fix.ElevationM ?? cell.ElevationM!.Value,
                EstimatedDriftCells = fix.ErrorCells,
                ShoreNormalDeg = null,
                AlongShoreCells = 0,
                BodyYawDeg = fix.BodyYawDeg is double yaw ? NavMath.Wrap360(yaw) : frame.State.BodyYawDeg
            };
            cursor = cursor with
            {
                Frame = frame with
                {
                    PositionValid = true,
                    State = state,
                    BodyKnown = frame.BodyKnown || fix.BodyYawDeg.HasValue
                }
            };
            var baseline = cursor;
            var suffix = new List<(MotionEvent, Cursor)>();
            foreach (var item in _history.Skip(cut + 1))
            {
                cursor = Advance(cursor, item.Event);
                suffix.Add((item.Event, cursor));
            }
            _baseline = baseline;
            _history.Clear();
            _history.AddRange(suffix);
            return Publish(cursor.Frame);
        }
    }

    internal TwinFrame SetPitchLocked(bool locked)
    {
        lock (_history)
        {
            var latest = Latest;
            var updated = latest with { Frame = latest.Frame with { PitchLocked = locked } };
            if (_history.Count == 0)
                _baseline = updated;
            else
                _history[^1] = (_history[^1].Event, updated);
            return Publish(updated.Frame);
        }
    }

    internal TwinFrame SetNorthTrusted(bool trusted)
    {
        lock (_history)
        {
            var latest = Latest;
            var updated = latest with { Frame = latest.Frame with { NorthTrusted = trusted } };
            if (_history.Count == 0)
                _baseline = updated;
            else
                _history[^1] = (_history[^1].Event, updated);
            return Publish(updated.Frame);
        }
    }

    private NavCell ValidateSite(GridPoint point, int layer, double? height)
    {
        var id = NavMath.Round(point, layer, _grid.Metadata.Spec);
        if (!_grid.TryGet(id, out var cell) || cell.Surface is Surface.Unknown or Surface.Blocked ||
            cell.ElevationM is not double ground || height is double h && !(Math.Abs(h - ground) <= .20))
            throw new InvalidOperationException("Unsupported position.");
        return cell;
    }

    private Cursor Integrate(Cursor cursor, long time)
    {
        var frame = cursor.Frame;
        var s = frame.State;
        double start = (frame.MonoMs - cursor.Since) / 1000d, end = (time - cursor.Since) / 1000d;
        if (cursor.World && end > start && frame.PositionValid)
        {
            if (cursor.JumpLength > 0)
                s = _model.Jump(s, cursor.JumpYaw, cursor.JumpLength, start, end);
            else if (frame.Phase == MotionPhase.Moving && (s.ActiveKeys & MotionModel.Directions) != 0)
            {
                s = _model.Integrate(s, s.ActiveKeys, cursor.InitialBody, start, end);
                if (double.IsFinite(s.Col) && double.IsFinite(s.Row))
                {
                    var spec = _grid.Metadata.Spec;
                    int col = Math.Clamp((int)Math.Round(s.Col), 0, spec.Width - 1);
                    int row = Math.Clamp((int)Math.Round(s.Row), 0, spec.Height - 1);
                    if (_grid.TryGet(new CellId(col, row, s.Layer), out var walkedCell) &&
                        walkedCell.ElevationM is double walkedElev && double.IsFinite(walkedElev))
                    {
                        s = s with { ElevationM = walkedElev };
                    }
                }
            }
        }
        return cursor with { Frame = frame with { MonoMs = time, State = s } };
    }

    private Cursor Advance(Cursor cursor, MotionEvent e)
    {
        bool world = e.InWorld && e.Mode == InputMode.World;
        if (!world) cursor = cursor with { World = false };
        cursor = Integrate(cursor, e.MonoMs);
        var f = cursor.Frame with { Seq = e.Seq };
        var s = f.State;
        var keys = s.ActiveKeys;
        const KeyMask movement = MotionModel.Directions | KeyMask.Ctrl | KeyMask.Shift;
        switch (e.Kind)
        {
            case MotionEventKind.TurnPulse when world:
                if (!f.PositionValid || !f.BodyKnown || !f.NorthTrusted || cursor.JumpLength > 0 ||
                    (keys & MotionModel.Directions) != 0 || (e.Keys & ~MotionModel.Directions) != 0)
                    throw new InvalidOperationException("Turn requires an anchored stationary body.");
                s = _model.Pulse(s, MotionModel.Heading(e.Keys, s.CameraYawDeg), e.PulseMs);
                f = f with { Phase = MotionPhase.Idle };
                cursor = cursor with { Since = e.MonoMs, InitialBody = s.BodyYawDeg, World = true };
                break;
            case MotionEventKind.Down:
            case MotionEventKind.Up:
                keys = e.Kind == MotionEventKind.Down ? keys | e.Keys : keys & ~e.Keys;
                if (cursor.JumpLength > 0 || (e.Keys & movement) == 0) break;
                if (world && cursor.World && f.Phase == MotionPhase.Moving &&
                    (keys & MotionModel.Directions) == 0 && e.MonoMs - cursor.Since is >= 40 and <= 130)
                {
                    var yaw = MotionModel.Heading(s.ActiveKeys, s.CameraYawDeg);
                    if (Math.Abs(NavMath.Wrap180(yaw - cursor.InitialBody)) > 1e-6)
                        s = _model.Pulse(s with { BodyYawDeg = cursor.InitialBody }, yaw, e.MonoMs - cursor.Since);
                }
                // A completed stair walk changes layer only at the rehearsed exit cell.
                if (world && e.Kind == MotionEventKind.Up && e.Landing is { } exit &&
                    Math.Round(s.Col) == exit.Col && Math.Round(s.Row) == exit.Row &&
                    _grid.TryGet(exit, out var stair) && stair.ElevationM is double elevation)
                    s = s with { Layer = exit.Layer, ElevationM = elevation };
                bool moving = world && (keys & MotionModel.Directions) != 0;
                if (moving)
                {
                    if (!f.PositionValid || !f.BodyKnown || !f.NorthTrusted)
                        throw new InvalidOperationException("Unanchored movement.");
                    _model.Profile.Gait(keys);
                    MotionProfile.LossSeconds(keys, s.BodyYawDeg, MotionModel.Heading(keys, s.CameraYawDeg));
                }
                var phase = e.WaitingForStepPrompt ? MotionPhase.WaitingForPrompt : MotionPhase.Moving;
                f = f with { Phase = moving ? phase : MotionPhase.Idle };
                s = s with { SpeedMps = 0 };
                cursor = cursor with { Since = e.MonoMs, InitialBody = s.BodyYawDeg, World = world };
                break;
            case MotionEventKind.CameraDx when world:
                if (cursor.JumpLength > 0 || (keys & MotionModel.Directions) != 0)
                    throw new InvalidOperationException("Camera requires stationary body.");
                s = MotionModel.Rotate(s, e.Dx * _model.Profile.DegreesPerDx);
                break;
            case MotionEventKind.JumpSeen when world:
                if (cursor.JumpLength > 0 || !f.PositionValid || e.ForwardM <= 0)
                    throw new InvalidOperationException("Missing jump evidence.");
                cursor = cursor with
                {
                    Since = e.MonoMs,
                    JumpLength = e.ForwardM,
                    JumpYaw = MotionModel.Heading(keys, s.CameraYawDeg),
                    World = true
                };
                s = s with { SpeedMps = 0 };
                f = f with { Phase = MotionPhase.Jumping };
                break;
            case MotionEventKind.Landed when world:
                if (cursor.JumpLength <= 0 || e.Landing is not CellId target || !_grid.TryGet(target, out _))
                    throw new InvalidOperationException("Unconfirmed landing.");
                double maxLandingError = Math.Max(2.0, Math.Min(6.0, s.EstimatedDriftCells + 1.5));
                if (NavMath.Distance(s.Col - target.Col, s.Row - target.Row) > maxLandingError)
                    throw new InvalidOperationException("Unconfirmed landing.");
                NavCell landedCell;
                try
                {
                    landedCell = ValidateSite(new(s.Col, s.Row), target.Layer, null);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
                {
                    landedCell = ValidateSite(new(target.Col, target.Row), target.Layer, null);
                    s = s with { Col = target.Col, Row = target.Row };
                }
                if (landedCell.Id.Layer != target.Layer)
                    throw new InvalidOperationException("Unconfirmed landing.");
                s = s with { ElevationM = landedCell.ElevationM!.Value, Layer = target.Layer };
                cursor = cursor with { JumpLength = 0, Since = e.MonoMs };
                f = f with { Phase = MotionPhase.Landing };
                break;
            case MotionEventKind.Contact when world:
                s = s with { SpeedMps = 0, EstimatedDriftCells = s.EstimatedDriftCells + Math.Abs(e.LateralM) / _model.Scale };
                cursor = cursor with { JumpLength = 0, Since = e.MonoMs };
                f = f with { Phase = e.LateralM == 0 ? MotionPhase.Blocked : MotionPhase.Sliding };
                break;
            case MotionEventKind.Settled:
                if (!world || keys != KeyMask.None || e.Keys != KeyMask.None || s.SpeedMps != 0 ||
                    cursor.JumpLength != 0 || f.Phase is not (MotionPhase.Blocked or MotionPhase.Sliding or MotionPhase.Landing))
                    throw new InvalidOperationException("Settling requires a stopped contact or landing.");
                f = f with { Phase = MotionPhase.Idle };
                cursor = cursor with { Since = e.MonoMs, InitialBody = s.BodyYawDeg, World = true };
                break;
            case MotionEventKind.Waterline when world:
                if (!f.PositionValid || f.Phase != MotionPhase.Idle || keys != KeyMask.None || !double.IsFinite(e.ShoreNormalDeg))
                    throw new InvalidOperationException("Waterline alignment requires a stationary pose.");
                double along = s.DriftAlong(e.ShoreNormalDeg + 90);
                s = s with { ShoreNormalDeg = e.ShoreNormalDeg, AlongShoreCells = along, EstimatedDriftCells = along };
                break;
            case MotionEventKind.NorthReset when world:
                if (f.Phase != MotionPhase.Idle || keys != KeyMask.None)
                    throw new InvalidOperationException("North reset requires a stationary pose.");
                s = MotionModel.Rotate(s, -s.CameraOffsetFromNorthDeg);
                break;
            case MotionEventKind.Reset:
                keys = KeyMask.None;
                s = s with { Col = double.NaN, Row = double.NaN, ElevationM = double.NaN, SpeedMps = 0 };
                f = f with
                {
                    PositionValid = false,
                    BodyKnown = false,
                    NorthTrusted = false,
                    PitchLocked = false,
                    Phase = MotionPhase.Idle
                };
                cursor = cursor with { JumpLength = 0 };
                break;
        }
        return cursor with { Frame = f with { State = s with { ActiveKeys = keys } } };
    }

    private TwinFrame Publish(TwinFrame frame)
    {
        foreach (var reader in _readers) reader.Writer.TryWrite(frame);
        return frame;
    }

    public async IAsyncEnumerable<TwinFrame> WatchAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var reader = Channel.CreateBounded<TwinFrame>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (_history)
        {
            _readers.Add(reader);
            reader.Writer.TryWrite(Latest.Frame);
        }
        try
        {
            await foreach (var frame in reader.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return frame;
        }
        finally
        {
            lock (_history) _readers.Remove(reader);
        }
    }
}
