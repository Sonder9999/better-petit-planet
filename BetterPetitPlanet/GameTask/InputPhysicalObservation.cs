namespace BetterPetitPlanet.GameTask;

public enum InputPhysicalState { Unknown, NoDownSeen, Held, Released }
public sealed record InputPhysicalObservation(long Epoch, bool Available, InputPhysicalState State);
