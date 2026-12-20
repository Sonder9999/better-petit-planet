using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using Newtonsoft.Json;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.NavigationV2;

public class NameplateProfileTest
{
    [Theory]
    [InlineData(NameplateColor.White, true)]
    [InlineData(NameplateColor.Blue, false)]
    public void TemplateCannotOverrideColor(NameplateColor option, bool accepted)
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(55));
        Cv2.PutText(frame, "SLICE", new Point(840, 420), HersheyFonts.HersheySimplex, .9, new Scalar(205, 224, 230), 3);
        using var template = new Mat(frame, new Rect(830, 390, 108, 42));
        var match = new CnNameplateDetector(color: option).Detect(frame, true, template);
        Assert.Equal(accepted, match.IsTemplateRecovery);
    }

    [Fact]
    public void BlueOptionDetectsOutlinedText()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(40));
        Cv2.PutText(frame, "SLICE", new Point(840, 420), HersheyFonts.HersheySimplex, .9, new Scalar(255, 170, 68), 3);
        Assert.Equal(NameplateState.InView, new CnNameplateDetector(color: NameplateColor.Blue).Detect(frame, true).State);
        Assert.NotEqual(NameplateState.InView, new CnNameplateDetector().Detect(frame, true).State);
    }

    [Theory]
    [InlineData("{}", NameplateColor.White)]
    [InlineData("""{"AutoFishing":{"RequireBlueLocalNameplate":true}}""", NameplateColor.Blue)]
    [InlineData("""{"General":{"NameplateColor":"White"},"Beachcombing":{"RequireBlueLocalNameplate":true}}""", NameplateColor.White)]
    public void ExplicitOptionWinsAndLegacyFlagsAreDropped(string json, NameplateColor expected)
    {
        var config = JsonConvert.DeserializeObject<AppConfig>(json)!;
        Assert.Equal(expected, config.General.NameplateColor);
        string saved = JsonConvert.SerializeObject(config);
        Assert.DoesNotContain("RequireBlueLocalNameplate", saved);
        Assert.Equal(expected.ToString(), Newtonsoft.Json.Linq.JObject.Parse(saved)["General"]!["NameplateColor"]!.ToString());
    }
}
