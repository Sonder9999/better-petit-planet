using System.Collections.Generic;
using BetterPetitPlanet.Core.Config;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

internal sealed record NameplateProfile(Scalar Lower, Scalar Upper, int? MaxSaturation = null,
    int DominantChannel = 0, int[]? MinimumDifferences = null)
{
    private static readonly Dictionary<NameplateColor, NameplateProfile> Profiles = new()
    {
        [NameplateColor.White] = new(new(185, 210, 220), Scalar.All(255), MaxSaturation: 35),
        [NameplateColor.Blue] = new(new(170, 90, 20), new(255, 225, 175), MinimumDifferences: [0, 25, 65])
    };

    public static NameplateProfile For(NameplateColor color) =>
        Profiles.GetValueOrDefault(color, Profiles[NameplateColor.White]);

    public bool Distinctive => MinimumDifferences is not null;

    public Mat Mask(Mat image)
    {
        var mask = new Mat();
        Cv2.InRange(image, Lower, Upper, mask);
        using var valid = new Mat();
        if (MaxSaturation is int saturation)
        {
            using var hsv = new Mat();
            Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, Scalar.All(0), new Scalar(180, saturation, 255), valid);
            Cv2.BitwiseAnd(mask, valid, mask);
        }
        if (MinimumDifferences is { } limits)
        {
            using var dominant = image.ExtractChannel(DominantChannel);
            for (int i = 0; i < limits.Length; i++)
            {
                if (limits[i] == 0) continue;
                using var channel = image.ExtractChannel(i);
                using var difference = new Mat();
                Cv2.Subtract(dominant, channel, difference);
                Cv2.Compare(difference, new Scalar(limits[i]), valid, CmpType.GE);
                Cv2.BitwiseAnd(mask, valid, mask);
            }
        }
        return mask;
    }

    public int Count(Mat image, Rect box)
    {
        using var crop = new Mat(image, box);
        using var mask = Mask(crop);
        return Cv2.CountNonZero(mask);
    }
}
