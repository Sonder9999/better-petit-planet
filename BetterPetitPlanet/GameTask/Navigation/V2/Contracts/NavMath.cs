using System;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

public static class NavMath
{
    public static double Wrap360(double degrees)
    {
        if (!double.IsFinite(degrees)) throw new ArgumentOutOfRangeException(nameof(degrees));
        double yaw = degrees % 360;
        return yaw < 0 ? yaw + 360 : yaw;
    }

    public static double Wrap180(double degrees)
    {
        double yaw = Wrap360(degrees);
        return yaw > 180 ? yaw - 360 : yaw;
    }

    public static double Bearing(double dCol, double dRow) =>
        Math.Abs(dCol) < 1e-9 && Math.Abs(dRow) < 1e-9
            ? 0 : Wrap360(Math.Atan2(dCol, -dRow) * (180 / Math.PI));

    public static (double Col, double Row) Unit(double yaw)
    {
        double rad = Wrap360(yaw) * (Math.PI / 180);
        return (Math.Sin(rad), -Math.Cos(rad));
    }

    public static double Distance(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    public static CellId Round(GridPoint point, int layer, GridSpec spec)
    {
        double x = Math.Round(point.Col), y = Math.Round(point.Row);
        if (!(x >= 0 && x < spec.Width && y >= 0 && y < spec.Height))
            throw new ArgumentOutOfRangeException(nameof(point));
        return new((int)x, (int)y, layer);
    }
}
