using static BetterPetitPlanet.Core.UpdateFilePaths;

namespace BetterPetitPlanet.Integrations.Update;

internal static class UpdatePaths
{
    public static bool IsAllowed(string relative, PackageKind kind, int schemaVersion)
    {
        if (IsProtected(relative))
            return false;
        return kind switch
        {
            PackageKind.DataPack => IsDataPackPath(relative),
            PackageKind.OCRModels => Under(relative, "Assets/Models/OCR") &&
                relative.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase),
            PackageKind.YOLOModels => (Under(relative, "Assets/Models/YOLO") &&
                relative.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) ||
                relative.Equals("Assets/Models/manifest.json", StringComparison.OrdinalIgnoreCase),
            PackageKind.Songs => Under(relative, "data/songs"),
            PackageKind.MusicSkins => Under(relative, "data/music-skins") || Under(relative, "data/instrument-skins"),
            PackageKind.BackpackAssets => Under(relative, "data/backpack_assets"),
            _ => (!Under(relative, "data") ||
                  (schemaVersion == 1 && Under(relative, "data/ocr"))) &&
                 !Under(relative, "Assets/Models/OCR") &&
                 (schemaVersion == 1 || (!Under(relative, "Assets/Models") && !IsDataPackPath(relative)))
        };
    }

    public static bool IsDataPackPath(string path) =>
        (Under(path, "Assets/Locales") && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ||
        (Under(path, "data/ocr") && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ||
        (Under(path, "Assets/Templates") &&
            new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".json" }
                .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) ||
        path.Equals("Assets/Data/flower_breeding_rules.json", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("Assets/Data/vision-overrides.json", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("Assets/Data/game-client-profiles.json", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("Assets/Data/gameta-wiki-rules.json", StringComparison.OrdinalIgnoreCase);

    public static bool IsUpdaterFile(string relative) =>
        Under(relative, "Updater") ||
        relative.Equals("Uninstall.exe", StringComparison.OrdinalIgnoreCase) ||
        (relative.IndexOf('/') < 0 && relative.StartsWith("BetterPetitPlanet.Updater.", StringComparison.OrdinalIgnoreCase));
}
