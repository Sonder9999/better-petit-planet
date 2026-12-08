using System.Text.Json.Nodes;
using BetterPetitPlanet.Core.DataSources.Gameta;
using Xunit;

namespace BetterPetitPlanet.Test.DataSources;

public sealed class NuxtPayloadDecoderTests
{
    [Fact]
    public void Decode_UnflattensRealNeighborPayload()
    {
        var root = NuxtPayloadDecoder.Decode(SanitizedHarFixtures.GametaNeighborYunguoPayload) as JsonObject;

        Assert.NotNull(root);
        var data = root!["data"] as JsonObject;
        Assert.NotNull(data);

        var yunguo = data!["n-zh-hans-yunguo"] as JsonObject;
        Assert.NotNull(yunguo);
        Assert.Equal(1010L, yunguo!["id"]!.GetValue<long>());
        Assert.Equal("yunguo", yunguo["slug"]!.GetValue<string>());
        Assert.Equal("云果", yunguo["name"]!.GetValue<string>());
        Assert.Equal("闷果儿", yunguo["nick"]!.GetValue<string>());
        Assert.Equal("禾夏", yunguo["galaxy"]!.GetValue<string>());
        Assert.Equal("9月19日", yunguo["bday"]!["short"]!.GetValue<string>());
        Assert.Equal("9月19日", yunguo["bday"]!["long"]!.GetValue<string>());

        var loves = yunguo["loves"] as JsonArray;
        Assert.NotNull(loves);
        Assert.Equal(2, loves!.Count);
        Assert.Equal("外婆菜饭", loves[0]!["name"]!.GetValue<string>());
        Assert.Equal("竹香苹果冰", loves[1]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void Decode_UnflattensRealRecipePayload()
    {
        var root = NuxtPayloadDecoder.Decode(SanitizedHarFixtures.GametaRecipeTeaPayload) as JsonObject;

        Assert.NotNull(root);
        var recipe = root!["data"]!["r-en-blissful-floral-and-fruit-tea"] as JsonObject;
        Assert.NotNull(recipe);
        Assert.Equal("Blissful Floral & Fruit Tea", recipe!["name"]!.GetValue<string>());
        Assert.Equal("Cooking Pot", recipe["cookware"]!.GetValue<string>());
        Assert.Equal(10L, recipe["facts"]!["sell"]!.GetValue<long>());
        Assert.Equal("Sweet", recipe["facts"]!["taste"]!.GetValue<string>());

        var ings = recipe["ings"] as JsonArray;
        Assert.NotNull(ings);
        Assert.Equal(2, ings!.Count);
        Assert.Equal("Fruit or Flower", ings[0]!["name"]!.GetValue<string>());
        Assert.Equal("Flower", ings[1]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void Decode_HandlesSetMapDateNegativeSentinelsAndCycles()
    {
        string payload = """
        [
          {"tags":1,"meta":4,"created":7,"missing":-1,"negZero":-5,"self":0},
          ["Set",2,3],
          "alpha",
          "beta",
          ["Map",5,6],
          "keyA",
          42,
          ["Date","2026-12-08T00:00:00.000Z"]
        ]
        """;

        var root = NuxtPayloadDecoder.Decode(payload) as JsonObject;

        Assert.NotNull(root);
        var tags = root!["tags"] as JsonArray;
        Assert.NotNull(tags);
        Assert.Equal("alpha", tags![0]!.GetValue<string>());
        Assert.Equal("beta", tags[1]!.GetValue<string>());
        Assert.Equal(42L, root["meta"]!["keyA"]!.GetValue<long>());
        Assert.Equal("2026-12-08T00:00:00.000Z", root["created"]!.GetValue<string>());
        Assert.Null(root["missing"]);
        Assert.Equal(0, root["negZero"]!.GetValue<int>());
        Assert.Null(root["self"]);
    }

    [Fact]
    public void ExtractNuxtDataFromHtml_DecodesEmbeddedScriptTag()
    {
        var decoded = NuxtPayloadDecoder.ExtractNuxtDataFromHtml(SanitizedHarFixtures.GametaNeighborsListHtml) as JsonObject;

        Assert.NotNull(decoded);
        Assert.True(decoded!["serverRendered"]!.GetValue<bool>());
        Assert.Equal("zh-hans", decoded["state"]!["$si18n:resolved-locale"]!.GetValue<string>());
    }
}
