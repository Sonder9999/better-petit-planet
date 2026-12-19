using System.Collections.Frozen;
using System.Drawing;

namespace BetterPetitPlanet.AutoInstrument.Skins;

public enum InstrumentSkinTexture
{
    NoteTap, NoteHold, NotePoint, Background, BackgroundGradient, BackgroundArch, BackgroundWing, HoldBeam,
    HitFlower, HitShockwave, HitSpark, HitRay, Preview
}

public sealed record InstrumentSkinPalette
{
    public Color Primary { get; init; } = Color.FromArgb(117, 224, 203);
    public Color Secondary { get; init; } = Color.FromArgb(209, 247, 144);
    public Color Hold { get; init; } = Color.FromArgb(105, 184, 220);
    public Color Background { get; init; } = Color.FromArgb(116, 15, 27, 40);
    public Color LaneGuide { get; init; } = Color.FromArgb(75, 255, 255, 255);
    public Color CenterGuide { get; init; } = Color.FromArgb(120, 255, 255, 255);
    public Color StrikeLine { get; init; } = Color.FromArgb(155, 224, 247, 253);
    public Color KeyLabel { get; init; } = Color.White;
    public Color AutoGlow { get; init; } = Color.FromArgb(152, 117, 224, 203);
    public Color ManualGlow { get; init; } = Color.FromArgb(170, 250, 210, 125);
}

public sealed record InstrumentSkin
{
    public const string DefaultId = "default";
    public string Id { get; init; } = DefaultId;
    public string? DisplayName { get; init; }
    public string? Author { get; init; }
    public string? LocalizationKey => Id == DefaultId ? "AutoInstrument.Skin.Default" : null;
    public InstrumentSkinPalette Palette { get; init; } = new();
    public IReadOnlyDictionary<InstrumentSkinTexture, InstrumentSkinAsset> Textures { get; init; } =
        FrozenDictionary<InstrumentSkinTexture, InstrumentSkinAsset>.Empty;
    public InstrumentSkinReference? Reference { get; init; }
    public double HitEffectDurationMs { get; init; } = 280;
    public double HitEffectScale { get; init; } = 1;

    public InstrumentSkinAsset? GetTexture(InstrumentSkinTexture texture) => Textures.GetValueOrDefault(texture);
    public static InstrumentSkin Default { get; } = new();
}

public sealed class InstrumentSkinAsset
{
    private readonly byte[] _pixels;

    internal InstrumentSkinAsset(int width, int height, int sourceWidth, int sourceHeight, byte[] pixels)
    {
        Width = width;
        Height = height;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        _pixels = pixels;
    }

    public int Width { get; }
    public int Height { get; }
    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public ReadOnlySpan<byte> PremultipliedBGRA => _pixels;
}

public sealed record InstrumentSkinInfo(
    string Id,
    string? DisplayName,
    string? Author = null,
    bool IsBuiltIn = false,
    string? Character = null,
    string? Region = null,
    string? Description = null,
    string? PreviewImagePath = null,
    uint AccentPrimary = 0x75E0CB,
    uint AccentSecondary = 0xD1F790,
    uint Backdrop = 0x12313A,
    string? RegionLocalizationKey = null,
    string? DescriptionLocalizationKey = null);
public enum InstrumentSkinLoadCode { Loaded, Missing, InvalidPackage, AssetUnavailable }
public sealed record InstrumentSkinLoadResult(string RequestedId, InstrumentSkin Skin, InstrumentSkinLoadCode Code)
{
    public string LocalizationKey => $"AutoInstrument.Skin.{Code}";
}
