using System;
using System.Drawing;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using Xunit;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class ViewportTest
{
    [Theory]
    [InlineData(2560, 1440, 96, 1280, 720)]
    [InlineData(2560, 1440, 120, 1280, 720)]
    [InlineData(2560, 1440, 144, 1280, 720)]
    [InlineData(1920, 1080, 96, 960, 540)]
    [InlineData(1920, 1080, 120, 960, 540)]
    [InlineData(1920, 1080, 144, 960, 540)]
    public void CenterMapping_UsesPhysicalClientPixels_WithoutRemultiplyingDpi(
        int width, int height, int dpi, int expectedX, int expectedY)
    {
        var vp = new NormalizedViewport(0, 0, width, height, dpi, 1);
        Assert.True(vp.IsValid);
        var center = vp.ToScreen(new Uv(0.5, 0.5));
        Assert.Equal(new Point(expectedX, expectedY), center);
    }

    [Fact]
    public void NegativeMonitorOrigin_MapsAndMatchesCursorCorrectly()
    {
        var vp = new NormalizedViewport(-2560, -1440, 2560, 1440, 144, 2);
        Assert.True(vp.IsValid);

        var pt = vp.ToScreen(new Uv(0.5, 0.5));
        Assert.Equal(new Point(-1280, -720), pt);
        Assert.True(vp.MatchesCursor(new Uv(0.5, 0.5), new Point(-1280 + 7, -720 - 4), 0.003));
        Assert.False(vp.MatchesCursor(new Uv(0.5, 0.5), new Point(-1280 + 8, -720), 0.003));
        // Outside left/top of monitor
        Assert.False(vp.MatchesCursor(new Uv(0.0, 0.0), new Point(-2561, -1440), 0.003));
    }

    [Fact]
    public void BottomRightBoundary_ClampsInsideClientArea()
    {
        var vp = new NormalizedViewport(100, 50, 1920, 1080, 96, 0);
        Assert.Equal(new Point(100, 50), vp.ToScreen(new Uv(0.0, 0.0)));
        Assert.Equal(new Point(100 + 1919, 50 + 1079), vp.ToScreen(new Uv(1.0, 1.0)));
        Assert.Equal(new Point(100 + 1919, 50 + 1079), vp.ToScreen(new Uv(1.25, 1.5)));
        Assert.Equal(new Point(100, 50), vp.ToScreen(new Uv(-0.5, -0.5)));
    }

    [Fact]
    public void TryClientRect_FloorsTopLeft_CeilsBottomRight_AndRejectsInvalid()
    {
        var vp = new NormalizedViewport(0, 0, 2560, 1440, 144, 1);
        Assert.True(vp.TryClientRect(new UvRect(0.030, 0.900, 0.136, 0.979), out var hud));
        Assert.Equal(76, hud.Left);   // floor(76.8)
        Assert.Equal(1296, hud.Top);  // floor(1296)
        Assert.Equal(349, hud.Right); // ceil(348.16)
        Assert.Equal(1410, hud.Bottom);

        Assert.False(vp.TryClientRect(new UvRect(0.5, 0.5, 0.5, 0.6), out _));
        Assert.False(vp.TryClientRect(new UvRect(0.6, 0.5, 0.4, 0.8), out _));
        Assert.False(vp.TryClientRect(new UvRect(double.NaN, 0.1, 0.5, 0.5), out _));
    }

    [Fact]
    public void CnNameplateAnchorOffset_ScalesLinearlyWithHeight()
    {
        double offset2K = CnNameplateDetector.AnchorOffsetYPerHeight * 1440.0;
        double offset1080 = CnNameplateDetector.AnchorOffsetYPerHeight * 1080.0;
        Assert.InRange(offset2K, 62.666, 62.668);
        Assert.InRange(offset1080, 46.999, 47.001);
    }

    [Fact]
    public void ScreenMetricProfile_RequiresRecalibration_WhenEnvironmentChanges()
    {
        var profile = ScreenMetricProfile.Cn2K;
        var vp2K = new NormalizedViewport(0, 0, 2560, 1440, 144, 1);
        var vp1080 = new NormalizedViewport(0, 0, 1920, 1080, 96, 1);

        Assert.False(profile.RequiresRecalibration(vp2K, profile));
        Assert.True(profile.RequiresRecalibration(vp1080, profile));
        Assert.True(profile.RequiresRecalibration(vp2K, profile with { MouseSpeed = 12 }));
        Assert.True(profile.RequiresRecalibration(vp2K, profile with { EnhancedPrecision = false }));
        Assert.True(profile.RequiresRecalibration(vp2K, profile with { GameSensitivityId = "other" }));
    }
}
