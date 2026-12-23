using System;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

internal static class ViewDirection
{
    // Recompute from world bearings, never rotate already camera-relative WASD twice.
    internal static KeyMask ForSegment(RouteSegment segment, double cameraYaw)
    {
        double bearing;
        if (segment.Kind == SegmentKind.Face) bearing = segment.ExpectedEnd.BodyYawDeg;
        else if (!segment.Edges.IsDefaultOrEmpty) bearing = segment.Edges[0].BearingDeg;
        else return segment.Keys;
        return (segment.Keys & ~MotionModel.Directions) | Keys(bearing, cameraYaw);
    }

    internal static KeyMask Keys(double bearing, double cameraYaw)
    {
        double sector = NavMath.Wrap360(bearing - cameraYaw) / 45;
        if (Math.Abs(sector - Math.Round(sector)) * 45.0 > MotionProfile.TurnToleranceDeg)
            throw new NavPlanException("UnalignedDirection", default, $"bearing={bearing}");
        return ((int)Math.Round(sector) % 8) switch
        {
            0 => KeyMask.W, 1 => KeyMask.W | KeyMask.D, 2 => KeyMask.D, 3 => KeyMask.S | KeyMask.D,
            4 => KeyMask.S, 5 => KeyMask.S | KeyMask.A, 6 => KeyMask.A, _ => KeyMask.W | KeyMask.A
        };
    }
}
