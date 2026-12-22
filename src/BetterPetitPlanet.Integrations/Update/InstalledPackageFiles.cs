namespace BetterPetitPlanet.Integrations.Update;

internal static class InstalledPackageFiles
{
    public static bool Missing(AppPathResolver paths, InstalledState state, PackageKind kind)
    {
        if (kind is PackageKind.Songs or PackageKind.MusicSkins)
            return false;

        var data = state.DataPackGeneration is Guid generation
            ? new AppPathResolver(paths.DataPackDirectory(generation)) : paths;
        if (state.PackageFiles.TryGetValue(kind, out var installed))
        {
            return installed.Any(file => !Exists(UpdateFilePaths.NormalizeRelative(file)));
        }

        // Legacy state contains digests only. Use the package layout and model manifest where available.
        return kind switch
        {
            PackageKind.App => !Exists("BetterPetitPlanet.App.exe"),
            PackageKind.RuntimeBase => MissingRuntime("OpenCvSharpExtern.dll") || MissingRuntime("onnxruntime.dll"),
            PackageKind.OCRModels => MissingModels("OCR"),
            PackageKind.YOLOModels => !Exists("Assets/Models/manifest.json") || MissingModels("YOLO"),
            PackageKind.DataPack => !new[] { "data/ocr", "Assets/Data", "Assets/Locales", "Assets/Templates" }
                .Any(directory => ContainsFiles(data.AppPath(directory), "*",
                    file => UpdatePaths.IsDataPackPath(Path.GetRelativePath(data.BaseDirectory, file).Replace('\\', '/')))),
            PackageKind.BackpackAssets => !Exists("data/backpack_assets/recognition_dataset/dataset_index.json"),
            _ => false
        };

        bool Exists(string relative)
        {
            if (UpdatePaths.IsDataPackPath(relative))
                return FileExists(data.AppPath(relative));
            return FileExists(paths.AppPath(relative)) ||
                (kind is PackageKind.App or PackageKind.RuntimeBase && UpdatePaths.IsUpdaterFile(relative) &&
                 FileExists(paths.AppPath($"{UpdateFilePaths.PendingUpdaterDirectory}/{relative}")));
        }

        bool MissingRuntime(string name) =>
            !Exists(name) && !Exists($"runtimes/win-x64/native/{name}");

        bool MissingModels(string modelKind)
        {
            string manifestPath = paths.AssetPath("Models/manifest.json");
            var manifest = FileExists(manifestPath) ? JSONStorage.Read<ModelFiles>(manifestPath) : null;
            string directory = $"Assets/Models/{modelKind}";
            var expected = manifest?.Models?.Values
                .SelectMany(entry => (entry?.LocaleFiles?.Values.AsEnumerable() ?? []).Append(entry?.File))
                .Where(file => !string.IsNullOrWhiteSpace(file))
                .Select(file => $"Assets/Models/{file!.Replace('\\', '/')}")
                .Where(file => UpdateFilePaths.Under(file, directory) &&
                    file.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
                .ToArray() ?? [];
            return expected.Length > 0
                ? expected.Any(file => !Exists(UpdateFilePaths.NormalizeRelative(file)))
                : !ContainsFiles(paths.AppPath(directory), "*.onnx", static _ => true);
        }
    }

    private static bool FileExists(string path)
    {
        UpdateFilePaths.EnsureNoReparsePoints(path);
        return File.Exists(path);
    }

    private static bool ContainsFiles(string directory, string pattern, Func<string, bool> matches)
    {
        UpdateFilePaths.EnsureNoReparsePoints(directory);
        return Directory.Exists(directory) && Directory.EnumerateFiles(directory, pattern, new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }).Any(matches);
    }

    private sealed record ModelFiles(Dictionary<string, ModelEntry>? Models);
    private sealed record ModelEntry(string? File, Dictionary<string, string>? LocaleFiles);
}
