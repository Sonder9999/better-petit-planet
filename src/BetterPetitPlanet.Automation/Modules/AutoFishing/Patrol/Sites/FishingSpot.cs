using System;
using System.Collections.Immutable;
using System.Numerics;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;

internal enum SpotKind { Point, Sweep }

internal sealed record FishingSpot(string Id, SpotKind Kind, CellId Stand, ImmutableArray<CellId> Path,
    double BodyYawDeg, double ViewYawDeg, ImmutableArray<int> WaterBodyIds, BigInteger Covered,
    double StopOverheadSec, double PenaltySec)
{
    internal CellId End => Path.IsDefaultOrEmpty ? Stand : Path[^1];

    internal double LengthCells
    {
        get
        {
            double length = 0;
            for (int i = 1; i < Path.Length; i++) length += Distance(Path[i - 1], Path[i]);
            return length;
        }
    }

    internal static double Distance(CellId a, CellId b) => NavMath.Distance(a.Col - b.Col, a.Row - b.Row);

    internal static string Key(MapKey key, CellId stand, double yaw, CellId? end = null)
    {
        string value = FormattableString.Invariant($"{key.Revision}/{stand.Col},{stand.Row},{stand.Layer}/{yaw}");
        if (end is { } p) value += FormattableString.Invariant($"/{p.Col},{p.Row},{p.Layer}");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    }
}

// Body masks occupy disjoint ranges in the same island-wide bitmap, including unknown targets.
internal sealed record WaterBody(int Id, BigInteger Mask, int Count, BigInteger Unknown,
    BigInteger Unreachable, BigInteger Height, BigInteger Occluded);

internal sealed record FishingSites(ImmutableArray<FishingSpot> Candidates, ImmutableArray<WaterBody> Bodies,
    ImmutableArray<CellId> Targets);
