using System.Collections.Immutable;
using System.Drawing;

namespace BetterPetitPlanet.Automation.Navigation.Contracts;

[Flags]
public enum Region : ushort
{
    None = 0,
    OpenArea = 1,
    Beach = 2,
    SeaCatching = 4,
    RiverBank = 8,
    Cliff = 16,
    Water = 32,
    Crop = 64,
    Ocean = 128,
    Dock = 256,
    Shoal = 512,
    FishingHint = 1024,
    Waterfall = 2048
}

public enum Surface { Unknown, Blocked, Clear, Buffer, SupportedEdge }
public enum EdgeKind { Ground, Ramp, Stair, Step }

public readonly record struct GridPoint(double Col, double Row);
public readonly record struct CellId(int Col, int Row, int Layer);
public readonly record struct MapKey(string Id, string Revision);
public readonly record struct Uv(double X, double Y);
public readonly record struct UvRect(double Left, double Top, double Right, double Bottom);

public readonly record struct NormalizedViewport(int ScreenX, int ScreenY, int Width, int Height, int DPI, long Revision)
{
    public bool IsValid => Width > 0 && Height > 0 && DPI > 0 && Revision >= 0 &&
        (long)ScreenX + Width - 1 <= int.MaxValue && (long)ScreenY + Height - 1 <= int.MaxValue;

    public Point ToScreen(Uv point)
    {
        if (!IsValid || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
            throw new ArgumentOutOfRangeException(nameof(point));
        static int Pixel(double value, int size) => (int)Math.Clamp(Math.Round(value * size), 0, size - 1);
        return new(ScreenX + Pixel(point.X, Width), ScreenY + Pixel(point.Y, Height));
    }

    public bool TryClientRect(UvRect roi, out Rectangle pixels)
    {
        pixels = Rectangle.Empty;
        if (!IsValid || !double.IsFinite(roi.Left) || !double.IsFinite(roi.Top) ||
            !double.IsFinite(roi.Right) || !double.IsFinite(roi.Bottom) ||
            roi.Left >= roi.Right || roi.Top >= roi.Bottom) return false;
        int left = (int)Math.Floor(Math.Clamp(roi.Left, 0, 1) * Width);
        int top = (int)Math.Floor(Math.Clamp(roi.Top, 0, 1) * Height);
        int right = (int)Math.Ceiling(Math.Clamp(roi.Right, 0, 1) * Width);
        int bottom = (int)Math.Ceiling(Math.Clamp(roi.Bottom, 0, 1) * Height);
        if (left >= right || top >= bottom) return false;
        pixels = Rectangle.FromLTRB(left, top, right, bottom);
        return true;
    }
}

public sealed record GridSpec(int Width, int Height, double MetersPerCell,
    double LevelMeters, double NorthYawDeg);

public readonly record struct NavCell(CellId Id, double? ElevationM, Region Tags,
    Surface Surface, double ClearanceM, double RiskSeconds,
    int? WaterBodyId, int? BankLayer, double? WaterSurfaceM)
{
    public bool StepSeam { get; init; }
    public CellId? SupportsTerrace { get; init; }
    public bool Narrow { get; init; }
    public bool StairOnly { get; init; }
    public bool NoLanding { get; init; }
    internal bool SupportedPerimeter { get; init; }
}

public sealed record NavEdge(CellId From, CellId To, EdgeKind Kind,
    double LengthM, double DeltaM, double BearingDeg, double ClearanceM,
    ImmutableArray<CellId> Swept, string EvidenceId);

public sealed record Anchor(string Id, GridPoint Point, int Layer,
    double? CameraYawDeg, double? BodyYawDeg, double ErrorCells);

public sealed record Atlas(string AssetId, string Digest, double PixelsPerCell,
    GridPoint GridAtPixelZero, double RotationDeg)
{
    public string? ImagePath { get; init; }
}

public sealed record MapMetadata(MapKey Key, GridSpec Spec, Atlas? Atlas,
    Anchor? Entrance, ImmutableArray<Anchor> Landmarks,
    bool SupportsMapUI, bool SupportsRescue);

public interface INavGridProvider
{
    MapMetadata Metadata { get; }
    IEnumerable<NavCell> Cells { get; }
    bool TryGet(CellId id, out NavCell cell);
    ImmutableArray<NavCell> At(int col, int row);
    ImmutableArray<NavEdge> EdgesFrom(CellId from);
}

public interface INavMapSource
{
    ValueTask<INavGridProvider> LoadAsync(string? mapId, CancellationToken ct);
}
