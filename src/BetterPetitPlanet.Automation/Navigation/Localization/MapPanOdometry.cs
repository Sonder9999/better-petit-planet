using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Navigation.Localization;

/// <summary>
/// Physical spatial constraint derived from M-map pan odometry and nameplate UV.
/// Masks contradictory quadrants out of template matching and global recovery.
/// </summary>
public readonly record struct MapSearchBounds(
    double MinCol,
    double MaxCol,
    double MinRow,
    double MaxRow,
    GridPoint? CoarseCenter = null,
    string? QuadrantLabel = null)
{
    public bool IsValid =>
        double.IsFinite(MinCol) && double.IsFinite(MaxCol) &&
        double.IsFinite(MinRow) && double.IsFinite(MaxRow) &&
        MaxCol > MinCol && MaxRow > MinRow;

    public bool IsConstrained(double widthCells, double heightCells) =>
        IsValid && (MinCol > 0.5 || MaxCol < widthCells - 0.5 || MinRow > 0.5 || MaxRow < heightCells - 0.5);

    public bool Contains(double col, double row) =>
        col >= MinCol && col <= MaxCol && row >= MinRow && row <= MaxRow;
}

public readonly record struct MapPanStep(KeyMask Keys, int HoldMs, bool IsMaxZoom);

/// <summary>
/// Tracks cumulative M-map camera panning from the default map-center view across min-zoom and max-zoom
/// centering stages, producing a coarse player displacement vector and quadrant search bounds with
/// center-axis overlap buffers so symmetric opposite quadrants are pruned cleanly.
/// </summary>
public sealed class MapPanOdometry
{
    private const double MinZoomCellsPerMsX = 0.48;
    private const double MinZoomCellsPerMsY = 0.40;
    private const double MaxZoomCellsPerMsX = 0.28;
    private const double MaxZoomCellsPerMsY = 0.26;
    private const double MinZoomViewportCellsX = 148.0;
    private const double MinZoomViewportCellsY = 92.0;
    private const double MaxZoomViewportCellsX = 79.0;
    private const double MaxZoomViewportCellsY = 49.5;

    private readonly GridSpec _spec;
    private readonly List<MapPanStep> _steps = [];
    private double _camCol;
    private double _camRow;

    public MapPanOdometry(GridSpec spec)
    {
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _camCol = spec.Width * 0.5;
        _camRow = spec.Height * 0.5;
    }

    public IReadOnlyList<MapPanStep> Steps => _steps;
    public int NetHoldXMs { get; private set; }
    public int NetHoldYMs { get; private set; }
    public GridPoint EstimatedCameraCenter => new(_camCol, _camRow);

    public void RecordPan(KeyMask keys, TimeSpan hold, bool isMaxZoom)
    {
        int ms = (int)Math.Round(hold.TotalMilliseconds);
        if (ms <= 0 || keys == KeyMask.None) return;

        int sx = 0, sy = 0;
        if (keys.HasFlag(KeyMask.D)) sx += 1;
        if (keys.HasFlag(KeyMask.A)) sx -= 1;
        if (keys.HasFlag(KeyMask.S)) sy += 1;
        if (keys.HasFlag(KeyMask.W)) sy -= 1;
        if (sx == 0 && sy == 0) return;

        _steps.Add(new MapPanStep(keys, ms, isMaxZoom));
        NetHoldXMs += sx * ms;
        NetHoldYMs += sy * ms;

        double diagScale = (sx != 0 && sy != 0) ? 0.78 : 1.0;
        double rateX = isMaxZoom ? MaxZoomCellsPerMsX : MinZoomCellsPerMsX;
        double rateY = isMaxZoom ? MaxZoomCellsPerMsY : MinZoomCellsPerMsY;

        double marginX = Math.Min(_spec.Width * 0.12, 18.0);
        double marginY = Math.Min(_spec.Height * 0.12, 18.0);
        _camCol = Math.Clamp(_camCol + sx * ms * rateX * diagScale, marginX, Math.Max(marginX, _spec.Width - marginX));
        _camRow = Math.Clamp(_camRow + sy * ms * rateY * diagScale, marginY, Math.Max(marginY, _spec.Height - marginY));
    }

    public GridPoint EstimatePlayerCell(Uv anchorUv, bool isMaxZoom, Uv targetCenter)
    {
        double viewW = isMaxZoom ? MaxZoomViewportCellsX : MinZoomViewportCellsX;
        double viewH = isMaxZoom ? MaxZoomViewportCellsY : MinZoomViewportCellsY;
        double col = Math.Clamp(_camCol + (anchorUv.X - targetCenter.X) * viewW, 0.0, Math.Max(0.0, _spec.Width - 1.0));
        double row = Math.Clamp(_camRow + (anchorUv.Y - targetCenter.Y) * viewH, 0.0, Math.Max(0.0, _spec.Height - 1.0));
        return new GridPoint(col, row);
    }

    public MapSearchBounds BuildSearchBounds(Uv anchorUv, bool isMaxZoom, Uv targetCenter)
    {
        double centerCol = _spec.Width * 0.5;
        double centerRow = _spec.Height * 0.5;
        var est = EstimatePlayerCell(anchorUv, isMaxZoom, targetCenter);
        double dx = est.Col - centerCol;
        double dy = est.Row - centerRow;

        double commitX = Math.Clamp(_spec.Width * 0.07, 8.0, 15.0);
        double commitY = Math.Clamp(_spec.Height * 0.07, 8.0, 15.0);
        double bufferX = Math.Clamp(_spec.Width * 0.12, 10.0, 24.0);
        double bufferY = Math.Clamp(_spec.Height * 0.12, 10.0, 24.0);

        double minCol = 0.0, maxCol = _spec.Width;
        double minRow = 0.0, maxRow = _spec.Height;
        string hTag = string.Empty, vTag = string.Empty;

        if (dx <= -commitX)
        {
            maxCol = Math.Min(_spec.Width, centerCol + bufferX);
            hTag = "W";
        }
        else if (dx >= commitX)
        {
            minCol = Math.Max(0.0, centerCol - bufferX);
            hTag = "E";
        }

        if (dy <= -commitY)
        {
            maxRow = Math.Min(_spec.Height, centerRow + bufferY);
            vTag = "N";
        }
        else if (dy >= commitY)
        {
            minRow = Math.Max(0.0, centerRow - bufferY);
            vTag = "S";
        }

        string label = (vTag + hTag) is { Length: > 0 } q ? q : "Center";
        return new MapSearchBounds(minCol, maxCol, minRow, maxRow, est, label);
    }
}
