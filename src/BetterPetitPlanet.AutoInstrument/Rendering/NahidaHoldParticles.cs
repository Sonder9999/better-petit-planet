namespace BetterPetitPlanet.AutoInstrument.Rendering;

public readonly record struct HoldParticleStyle(
    string Texture,
    double Size,
    double LifeMs,
    double IntervalMs,
    double Opacity,
    uint Color,
    string Motion,
    bool Additive)
{
    public int Slots => IntervalMs > 0 ? (int)Math.Ceiling(LifeMs / IntervalMs) : 1;
}

public readonly record struct HoldParticle(double X, double Y, double Size, double Rotation, double Alpha);

/// <summary>Exact ten-layer Nahida hold particle choreography matching the reference implementation.</summary>
public static class NahidaHoldParticles
{
    public static readonly string[] RequiredTextureNames = ["clover", "ring", "star", "glow", "dot"];

    public static IReadOnlyList<HoldParticleStyle> Styles { get; } = Array.AsReadOnly<HoldParticleStyle>(
    [
        new("glow", 210, 1500, 0, .15, 0x164d3b, "ambient", false),
        new("glow", 170, 1500, 0, .12, 0x78e3c5, "ambient", false),
        new("glow", 125, 1000, 0, .22, 0xffe5a0, "ambient", true),
        new("clover", 154, 300, 250, .42, 0xfff0c0, "expand", true),
        new("ring", 190, 350, 250, .20, 0xffecbb, "expand", true),
        new("ring", 202, 500, 250, .19, 0x78e3c5, "expand", false),
        new("ring", 148, 500, 200, .12, 0x78e3c5, "expand", true),
        new("clover", 183, 600, 400, .16, 0xffffff, "expand", false),
        new("dot", 16, 380, 100, .88, 0x78e3c5, "drift", true),
        new("star", 34, 500, 200, .86, 0xffedac, "drift", true),
    ]);

    public static string AssetRelativePath(string textureName) =>
        textureName.Contains('/') ? textureName : $"assets/hold/{textureName}.png";

    public static HoldParticle? Evaluate(HoldParticleStyle style, int noteIndex, int layerIndex, int slot, double ageMs)
    {
        if (!double.IsFinite(ageMs) || ageMs < 0)
            return null;
        if (slot < 0 || slot >= style.Slots)
            return null;
        if (style.Motion == "ambient")
            return new HoldParticle(0, 0, style.Size, 0, style.Opacity * Math.Min(1, ageMs / 100.0 + .3));

        double serial = Math.Floor(ageMs / style.IntervalMs) - slot;
        double progress = (ageMs - serial * style.IntervalMs) / style.LifeMs;
        if (serial < 0 || progress >= 1)
            return null;

        double alpha = style.Opacity * Math.Min(1, progress * 8.0) * (1.0 - progress);
        if (style.Motion == "expand")
            return new HoldParticle(0, 0, style.Size * (.65 + progress * .45), 0, alpha);

        double angle = (noteIndex * 41 + layerIndex * 73 + serial * 137.508) * Math.PI / 180.0;
        double radius = 48.0 + progress * 52.0;
        return new HoldParticle(
            Math.Cos(angle) * radius,
            Math.Sin(angle) * radius - progress * 12.0,
            style.Size * (1.0 - progress * .45),
            angle * .2,
            alpha);
    }
}
