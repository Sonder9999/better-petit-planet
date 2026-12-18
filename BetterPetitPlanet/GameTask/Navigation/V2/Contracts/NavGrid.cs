using System;
using System.Collections.Immutable;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

[Flags]
public enum Region : ushort {
    None = 0, OpenArea = 1, Beach = 2, SeaCatching = 4, RiverBank = 8,
    Cliff = 16, Water = 32, Crop = 64, Ocean = 128, Dock = 256,
    Shoal = 512, FishingHint = 1024, Waterfall = 2048
}
public enum Surface { Unknown, Blocked, Clear, Buffer, SupportedEdge }
public enum EdgeKind { Ground, Ramp, Stair, Step }
public readonly record struct GridPoint(double Col, double Row);
public readonly record struct CellId(int Col, int Row, int Layer);
public readonly record struct MapKey(string Id, string Revision);
public sealed record GridSpec(int Width, int Height, double MetersPerCell,
    double LevelMeters, double NorthYawDeg);
public readonly record struct NavCell(CellId Id, double? ElevationM, Region Tags,
    Surface Surface, double ClearanceM, double RiskSeconds,
    int? WaterBodyId, int? BankLayer, double? WaterSurfaceM)
{
    // A surveyed seam is sweep evidence only. Narrow terraces cannot be used as stops.
    public bool StepSeam { get; init; }
    // A partial dry strip may brace a particular terrace, never act as a landing.
    public CellId? SupportsTerrace { get; init; }
    public bool Narrow { get; init; }
    public bool StairOnly { get; init; }
    public bool NoLanding { get; init; }
    // Dense orchard cores can merge into the building mask. Never use this for jumping.
    internal bool SupportedPerimeter { get; init; }
}
public sealed record NavEdge(CellId From, CellId To, EdgeKind Kind,
    double LengthM, double DeltaM, double BearingDeg, double ClearanceM,
    ImmutableArray<CellId> Swept, string EvidenceId);
public sealed record Anchor(string Id, GridPoint Point, int Layer,
    double? CameraYawDeg, double? BodyYawDeg, double ErrorCells);
public sealed record Atlas(string AssetId, string Digest, double PixelsPerCell,
    GridPoint GridAtPixelZero, double RotationDeg);
public sealed record MapMetadata(MapKey Key, GridSpec Spec, Atlas? Atlas,
    Anchor? Entrance, ImmutableArray<Anchor> Landmarks,
    bool SupportsMapUi, bool SupportsRescue);
