using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Automation.Modules.Farming;

public enum GridDirection { Forward, Backward, Left, Right }
public enum GridMoveMode { SlowWalk, Walk, Sprint }

public sealed record StepCalibrationProfile
{
    public int SlowWalkMsPerGrid { get; init; } = 686;
    public int WalkMsPerGrid { get; init; } = 201;
    public int SprintMsPerGrid { get; init; } = 144;
    public int SlowWalkNetOffsetMs { get; init; } = 40;
    public int WalkNetOffsetMs { get; init; } = 80;
    public int SprintNetOffsetMs { get; init; } = -160;

    public int DurationMs(double grids, GridMoveMode mode, int? netOffsetMsOverride = null)
    {
        if (!double.IsFinite(grids) || grids <= 0)
            return 0;

        var (perGrid, defaultOffset) = mode switch
        {
            GridMoveMode.SlowWalk => (SlowWalkMsPerGrid, SlowWalkNetOffsetMs),
            GridMoveMode.Sprint => (SprintMsPerGrid, SprintNetOffsetMs),
            _ => (WalkMsPerGrid, WalkNetOffsetMs)
        };
        int offset = netOffsetMsOverride ?? defaultOffset;
        // For micro-steps, scale the brake-coast deduction with distance.
        double effectiveOffset = offset < 0 ? offset * Math.Min(1, grids / 2) : offset;
        double duration = Math.Round(grids * perGrid + effectiveOffset, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(duration, 60, int.MaxValue);
    }
}

public sealed class GridMovementController
{
    private readonly object _gate = new();
    private GridMove? _move;
    private bool _available;
    private long? _baseline;
    private long? _startedAt;

    public StepCalibrationProfile Calibration { get; } = new();

    public bool TryRequestMove(GridDirection direction, double grids, bool sprint = false) =>
        TryRequestMove(direction, grids, sprint ? GridMoveMode.Sprint : GridMoveMode.Walk);

    /// <summary>Queues one calibrated move for the owning automation run.</summary>
    public bool TryRequestMove(GridDirection direction, double grids, GridMoveMode mode, int? netOffsetMsOverride = null)
    {
        GameAction? action = direction switch
        {
            GridDirection.Forward => GameAction.MoveForward,
            GridDirection.Backward => GameAction.MoveBackward,
            GridDirection.Left => GameAction.MoveLeft,
            GridDirection.Right => GameAction.MoveRight,
            _ => null
        };
        if (action is null || !Enum.IsDefined(mode) || !double.IsFinite(grids) || grids <= 0)
            return false;

        GameAction? modifier = mode switch
        {
            GridMoveMode.SlowWalk => GameAction.SlowWalk,
            GridMoveMode.Sprint => GameAction.Sprint,
            _ => null
        };
        lock (_gate)
        {
            if (!_available || _move is not null)
                return false;
            _move = new(action.Value, modifier, Calibration.DurationMs(Math.Clamp(grids, .25, 50), mode, netOffsetMsOverride));
            return true;
        }
    }

    internal AutomationTickResult Tick(AutomationTickContext context)
    {
        lock (_gate)
        {
            _available = context.Interruption == GuardStopReason.None && !context.StopToken.IsCancellationRequested &&
                SceneGuard.IsPlayable(context.Perception);
            if (!_available)
                ClearMove();
            if (_move is not { } move)
                return new(SafeToEat: _available);

            if (_baseline is null)
            {
                _baseline = context.Perception!.Frame.CapturedTimestamp;
                return Moving(new(AutomationCommandKind.HoldAction, move.Action)
                {
                    ActionModifier = move.Modifier,
                    ActionHoldMs = move.DurationMs,
                    LeaseRequiresFreshEvidence = true
                });
            }

            if (context.InputReceipt is { Accepted: false })
            {
                ClearMove();
                return new(SafeToEat: true);
            }
            if (_startedAt is null && context.InputReceipt is { Accepted: true } receipt)
                _startedAt = receipt.Timestamp;
            if (_startedAt is { } started && context.PulseReleasedAt >= started)
            {
                ClearMove();
                return new(SafeToEat: true);
            }
            return Moving(new(AutomationCommandKind.RenewLease, StartsNewWork: false) { LeaseRequiresFreshEvidence = true });
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _available = false;
            ClearMove();
        }
    }

    private AutomationTickResult Moving(AutomationCommand command) =>
        new(command, IncompatibleWithGuards: true) { InputBaselineTimestamp = _baseline };

    private void ClearMove()
    {
        _move = null;
        _baseline = _startedAt = null;
    }

    private sealed record GridMove(GameAction Action, GameAction? Modifier, int DurationMs);
}
