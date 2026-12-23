namespace BetterPetitPlanet.Perception;

/// <summary>Canonical logical model keys declared in <c>Assets/Models/manifest.json</c>.</summary>
public static class VisionModelKeys
{
    public const string Fishing = "fishing";
    public const string Tree = "tree";
    public const string Flower = "flower";
    public const string OCRRec = "ocr_rec";
    public const string OCRDet = "ocr_det";
}

/// <summary>Canonical class keys emitted by the fishing YOLO detector.</summary>
public static class FishingModelClasses
{
    public const string SingleShadow = "single_shadow";
    public const string FiveSchool = "five_school";
    public const string GoldenShadow = "golden_shadow";
    public const string Bobber = "bobber";
    public const string AimRingSolid = "aim_ring_solid";
    public const string AimRingDashed = "aim_ring_dashed";
}
