namespace BetterPetitPlanet.Core.Config;

public enum GameAction
{
    EatFood,
    ToolWheel,
    Interact,
    Sprint,
    Jump,
    Cancel,
    MoveForward,
    MoveBackward,
    MoveLeft,
    MoveRight,
    SlowWalk,
    RhythmUp,
    RhythmLeft,
    RhythmRight,
    InstrumentLane1,
    InstrumentLane2,
    InstrumentLane3,
    InstrumentLane4,
    InstrumentLane5,
    InstrumentLane6,
    InstrumentLane7,
    ToggleMap,
    Inventory
}

/// <summary>In-game Windows virtual keys. Use zero for an unbound action.</summary>
public sealed record GameKeyBindings
{
    public ushort ToggleMap { get; init; } = 0x4D;
    public ushort Inventory { get; init; } = 0x45;
    public ushort EatFood { get; init; } = 0x5A;
    public ushort ToolWheel { get; init; } = 0x09;
    public ushort Interact { get; init; } = 0x46;
    public ushort Sprint { get; init; } = 0xA0;
    public ushort Jump { get; init; } = 0x20;
    public ushort Cancel { get; init; } = 0x1B;
    public ushort MoveForward { get; init; } = 0x57;
    public ushort MoveBackward { get; init; } = 0x53;
    public ushort MoveLeft { get; init; } = 0x41;
    public ushort MoveRight { get; init; } = 0x44;
    public ushort SlowWalk { get; init; } = 0xA2;
    public ushort RhythmUp { get; init; } = 0x57;
    public ushort RhythmLeft { get; init; } = 0x41;
    public ushort RhythmRight { get; init; } = 0x44;
    public ushort InstrumentLane1 { get; init; } = 0x41;
    public ushort InstrumentLane2 { get; init; } = 0x53;
    public ushort InstrumentLane3 { get; init; } = 0x44;
    public ushort InstrumentLane4 { get; init; } = 0x46;
    public ushort InstrumentLane5 { get; init; } = 0x4A;
    public ushort InstrumentLane6 { get; init; } = 0x4B;
    public ushort InstrumentLane7 { get; init; } = 0x4C;

    public GameKeyBindings WithBinding(GameAction action, ushort key) => action switch
    {
        GameAction.ToggleMap => this with { ToggleMap = key },
        GameAction.Inventory => this with { Inventory = key },
        GameAction.EatFood => this with { EatFood = key },
        GameAction.ToolWheel => this with { ToolWheel = key },
        GameAction.Interact => this with { Interact = key },
        GameAction.Sprint => this with { Sprint = key },
        GameAction.Jump => this with { Jump = key },
        GameAction.Cancel => this with { Cancel = key },
        GameAction.MoveForward => this with { MoveForward = key },
        GameAction.MoveBackward => this with { MoveBackward = key },
        GameAction.MoveLeft => this with { MoveLeft = key },
        GameAction.MoveRight => this with { MoveRight = key },
        GameAction.SlowWalk => this with { SlowWalk = key },
        GameAction.RhythmUp => this with { RhythmUp = key },
        GameAction.RhythmLeft => this with { RhythmLeft = key },
        GameAction.RhythmRight => this with { RhythmRight = key },
        GameAction.InstrumentLane1 => this with { InstrumentLane1 = key },
        GameAction.InstrumentLane2 => this with { InstrumentLane2 = key },
        GameAction.InstrumentLane3 => this with { InstrumentLane3 = key },
        GameAction.InstrumentLane4 => this with { InstrumentLane4 = key },
        GameAction.InstrumentLane5 => this with { InstrumentLane5 = key },
        GameAction.InstrumentLane6 => this with { InstrumentLane6 = key },
        GameAction.InstrumentLane7 => this with { InstrumentLane7 = key },
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public ushort Resolve(GameAction action) => action switch
    {
        GameAction.ToggleMap => ToggleMap,
        GameAction.Inventory => Inventory,
        GameAction.EatFood => EatFood,
        GameAction.ToolWheel => ToolWheel,
        GameAction.Interact => Interact,
        GameAction.Sprint => Sprint,
        GameAction.Jump => Jump,
        GameAction.Cancel => Cancel,
        GameAction.MoveForward => MoveForward,
        GameAction.MoveBackward => MoveBackward,
        GameAction.MoveLeft => MoveLeft,
        GameAction.MoveRight => MoveRight,
        GameAction.SlowWalk => SlowWalk,
        GameAction.RhythmUp => RhythmUp,
        GameAction.RhythmLeft => RhythmLeft,
        GameAction.RhythmRight => RhythmRight,
        GameAction.InstrumentLane1 => InstrumentLane1,
        GameAction.InstrumentLane2 => InstrumentLane2,
        GameAction.InstrumentLane3 => InstrumentLane3,
        GameAction.InstrumentLane4 => InstrumentLane4,
        GameAction.InstrumentLane5 => InstrumentLane5,
        GameAction.InstrumentLane6 => InstrumentLane6,
        GameAction.InstrumentLane7 => InstrumentLane7,
        _ => 0
    };
}
