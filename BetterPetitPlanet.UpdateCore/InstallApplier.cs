using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace BetterPetitPlanet.UpdateCore;

public enum PackageKind
{
    RuntimeBase,
    App,
    OcrModels,
    YoloModels,
    Songs,
    MusicSkins,
    BackpackAssets
}

public sealed record InstallOptions(
    string TargetDirectory,
    bool InstallOcrModels = true,
    bool InstallSongs = true,
    bool InstallMusicSkins = true,
    bool CreateDesktopShortcut = false,
    bool UseMirror = true,
    string? CustomMirror = null,
    bool CreateStartMenuShortcut = true,
    bool InstallBackpackAssets = true,
    bool InstallYoloModels = true);

public sealed record InstallProgress(
    string Stage,
    double OverallPercent,
    string Detail);

public sealed class InstallApplier
{
    private const string InstallStateRelativePath = "config/install-state.json";

    private static readonly string[] ProtectedPrefixes =
    [
        "config/",
        "data/logs/",
        "data/diagnostics/",
        "data/cache/",
        "data/map_scanner/",
        "data/blueprint_guide/",
        "data/snapshots/",
        "data/validation/",
        "data/backpack_icons/",
        "data/backpack_scanner/",
        "data/fishing_samples/",
        "data/navigation/",
        "data/state/",
        "data/mihoyo_cookies.json",
        "data/act.mihoyo.com_cookies.json",
        "data/market_best_cache.json",
        "data/wiki_display_settings.json",
        "data/wiki_unlocks.json"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly PackageDownloader _downloader;

    public InstallApplier(PackageDownloader? downloader = null)
    {
        _downloader = downloader ?? new PackageDownloader();
    }

    public static InstalledState LoadInstalledState(string targetDirectory)
    {
        var statePath = Path.Combine(targetDirectory, InstallStateRelativePath);
        if (!File.Exists(statePath))
        {
            return new InstalledState();
        }

        try
        {
            var json = File.ReadAllText(statePath);
            return JsonSerializer.Deserialize<InstalledState>(json, JsonOptions) ?? new InstalledState();
        }
        catch
        {
            return new InstalledState();
        }
    }

    public static void SaveInstalledState(string targetDirectory, InstalledState state)
    {
        var statePath = Path.Combine(targetDirectory, InstallStateRelativePath);
        var dir = Path.GetDirectoryName(statePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        state.UpdatedAt = DateTimeOffset.Now;
        var json = JsonSerializer.Serialize(state, JsonOptions);
        var tempPath = statePath + ".tmp";
        File.WriteAllText(tempPath, json);
        if (File.Exists(statePath))
        {
            File.Replace(tempPath, statePath, null);
        }
        else
        {
            File.Move(tempPath, statePath);
        }
    }

    public static string ComputeEffectiveAssetSignature(PackageAsset asset)
    {
        if (asset.Files is { Count: > 0 })
        {
            var joined = string.Join(
                ";",
                asset.Files
                    .OrderBy(f => string.IsNullOrWhiteSpace(f.RelativePath) ? f.FileName : f.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Select(f => $"{(string.IsNullOrWhiteSpace(f.RelativePath) ? f.FileName : f.RelativePath)}:{f.Sha256?.Trim().ToLowerInvariant()}"));
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        return asset.Sha256?.Trim().ToLowerInvariant() ?? string.Empty;
    }

    private static bool AreAllDeclaredFilesPresent(PackageAsset asset, string targetDirectory)
    {
        if (asset.Files is not { Count: > 0 })
        {
            return true;
        }

        var extractRoot = string.IsNullOrWhiteSpace(asset.TargetSubPath)
            ? targetDirectory
            : Path.Combine(targetDirectory, asset.TargetSubPath);

        foreach (var file in asset.Files)
        {
            var rel = string.IsNullOrWhiteSpace(file.RelativePath) ? file.FileName : file.RelativePath;
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }

            if (!File.Exists(Path.Combine(extractRoot, rel)))
            {
                return false;
            }
        }

        return true;
    }

    public static bool ShouldDownloadComponent(
        PackageKind kind,
        PackageAsset? asset,
        InstalledState state,
        string targetDirectory,
        bool forceAll = false)
    {
        if (asset is null || (string.IsNullOrWhiteSpace(asset.Url) && (asset.Files is null || asset.Files.Count == 0)))
        {
            return false;
        }

        if (forceAll || kind == PackageKind.App)
        {
            return true;
        }

        var expectedSig = ComputeEffectiveAssetSignature(asset);

        return kind switch
        {
            PackageKind.RuntimeBase =>
                !string.Equals(state.RuntimeBaseSha256, expectedSig, StringComparison.OrdinalIgnoreCase)
                || (!File.Exists(Path.Combine(targetDirectory, "app", "coreclr.dll"))
                    && !File.Exists(Path.Combine(targetDirectory, "coreclr.dll"))),

            PackageKind.OcrModels =>
                !string.Equals(state.OcrModelsSha256, expectedSig, StringComparison.OrdinalIgnoreCase)
                || (asset.Files is { Count: > 0 }
                    ? !AreAllDeclaredFilesPresent(asset, targetDirectory)
                    : (!(File.Exists(Path.Combine(targetDirectory, "app", "Assets", "Models", "Ocr", "ch_PP-OCRv3_rec_infer.onnx"))
                          && File.Exists(Path.Combine(targetDirectory, "app", "Assets", "Models", "Ocr", "ch_PP-OCRv3_det_infer.onnx")))
                        && !(File.Exists(Path.Combine(targetDirectory, "Assets", "Models", "Ocr", "ch_PP-OCRv3_rec_infer.onnx"))
                             && File.Exists(Path.Combine(targetDirectory, "Assets", "Models", "Ocr", "ch_PP-OCRv3_det_infer.onnx"))))),

            PackageKind.YoloModels =>
                !string.Equals(state.YoloModelsSha256, expectedSig, StringComparison.OrdinalIgnoreCase)
                || !AreAllDeclaredFilesPresent(asset, targetDirectory),

            PackageKind.Songs =>
                !string.Equals(state.SongsSha256, expectedSig, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(Path.Combine(targetDirectory, "data", "songs")),

            PackageKind.MusicSkins =>
                !string.Equals(state.MusicSkinsSha256, expectedSig, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(Path.Combine(targetDirectory, "data", "music-skins")),

            PackageKind.BackpackAssets =>
                !string.Equals(state.BackpackAssetsSha256, expectedSig, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(Path.Combine(targetDirectory, "data", "backpack_assets", "recognition_dataset", "dataset_index.json")),

            _ => true
        };
    }

    public async Task ApplyManifestAsync(
        ReleaseManifest manifest,
        InstallOptions options,
        string? manifestBaseDirectory = null,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targetDir = Path.GetFullPath(options.TargetDirectory);
        Directory.CreateDirectory(targetDir);
        CleanupStaleOldFiles(targetDir);

        var state = LoadInstalledState(targetDir);
        var plan = new List<(PackageKind Kind, string Label, PackageAsset Asset)>();

        if (ShouldDownloadComponent(PackageKind.RuntimeBase, manifest.Packages.RuntimeBase, state, targetDir))
        {
            plan.Add((PackageKind.RuntimeBase, "运行时底座", manifest.Packages.RuntimeBase!));
        }

        if (manifest.Packages.App is not null)
        {
            plan.Add((PackageKind.App, "核心程序增量包", manifest.Packages.App));
        }

        if (options.InstallOcrModels &&
            ShouldDownloadComponent(PackageKind.OcrModels, manifest.Packages.OcrModels, state, targetDir))
        {
            plan.Add((PackageKind.OcrModels, "OCR 识别模型", manifest.Packages.OcrModels!));
        }

        if (options.InstallYoloModels &&
            ShouldDownloadComponent(PackageKind.YoloModels, manifest.Packages.YoloModels, state, targetDir))
        {
            plan.Add((PackageKind.YoloModels, "YOLO 视觉模型", manifest.Packages.YoloModels!));
        }

        if (options.InstallSongs &&
            ShouldDownloadComponent(PackageKind.Songs, manifest.Packages.Songs, state, targetDir))
        {
            plan.Add((PackageKind.Songs, "内置精选曲谱", manifest.Packages.Songs!));
        }

        if (options.InstallMusicSkins &&
            ShouldDownloadComponent(PackageKind.MusicSkins, manifest.Packages.MusicSkins, state, targetDir))
        {
            plan.Add((PackageKind.MusicSkins, "演奏皮肤资源", manifest.Packages.MusicSkins!));
        }

        if (options.InstallBackpackAssets &&
            ShouldDownloadComponent(PackageKind.BackpackAssets, manifest.Packages.BackpackAssets, state, targetDir))
        {
            plan.Add((PackageKind.BackpackAssets, "背包图标资源", manifest.Packages.BackpackAssets!));
        }

        if (plan.Count == 0)
        {
            progress?.Report(new InstallProgress("已完成", 100, "所有选中组件均为最新，无需下载。"));
            return;
        }

        var stagingDir = Path.Combine(
            Path.GetTempPath(),
            "BetterPetitPlanetSetup",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);

        try
        {
            var stepWeight = 90.0 / plan.Count;

            for (var i = 0; i < plan.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (kind, label, asset) = plan[i];
                var basePercent = i * stepWeight;

                var extractRoot = string.IsNullOrWhiteSpace(asset.TargetSubPath)
                    ? targetDir
                    : Path.Combine(targetDir, asset.TargetSubPath);

                if (asset.Files is { Count: > 0 })
                {
                    await DeployMultiFileAssetAsync(
                        asset,
                        label,
                        extractRoot,
                        targetDir,
                        stagingDir,
                        basePercent,
                        stepWeight,
                        manifestBaseDirectory,
                        options,
                        manifest.Mirrors,
                        progress,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var fileName = string.IsNullOrWhiteSpace(asset.FileName)
                        ? $"{kind.ToString().ToLowerInvariant()}.zip"
                        : asset.FileName;
                    var localAssetPath = Path.Combine(stagingDir, fileName);

                    var downloadProgress = new Progress<DownloadProgress>(dp =>
                    {
                        var overall = basePercent + (dp.Percentage / 100.0) * (stepWeight * 0.7);
                        var sizeText = dp.TotalBytes > 0
                            ? $"{FormatBytes(dp.BytesReceived)} / {FormatBytes(dp.TotalBytes)}"
                            : FormatBytes(dp.BytesReceived);
                        progress?.Report(new InstallProgress($"正在下载{label}", overall, sizeText));
                    });

                    progress?.Report(new InstallProgress($"正在下载{label}", basePercent, "连接下载源..."));
                    await _downloader.DownloadPackageAsync(
                        asset,
                        localAssetPath,
                        label,
                        manifestBaseDirectory,
                        options.UseMirror,
                        options.CustomMirror,
                        manifest.Mirrors,
                        downloadProgress,
                        cancellationToken).ConfigureAwait(false);

                    if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        progress?.Report(new InstallProgress($"正在部署{label}", basePercent + stepWeight * 0.75, "正在解压并保护用户数据..."));
                        ExtractArchiveSafely(localAssetPath, extractRoot, targetDir, kind);
                    }
                    else
                    {
                        progress?.Report(new InstallProgress($"正在部署{label}", basePercent + stepWeight * 0.75, $"正在写入 {fileName}..."));
                        DeployRawFileSafely(localAssetPath, extractRoot, fileName);
                    }
                }

                var effectiveSig = ComputeEffectiveAssetSignature(asset);
                switch (kind)
                {
                    case PackageKind.RuntimeBase:
                        state.RuntimeBaseSha256 = effectiveSig;
                        break;
                    case PackageKind.App:
                        state.AppVersion = manifest.Version;
                        break;
                    case PackageKind.OcrModels:
                        state.OcrModelsSha256 = effectiveSig;
                        break;
                    case PackageKind.YoloModels:
                        state.YoloModelsSha256 = effectiveSig;
                        break;
                    case PackageKind.Songs:
                        state.SongsSha256 = effectiveSig;
                        break;
                    case PackageKind.MusicSkins:
                        state.MusicSkinsSha256 = effectiveSig;
                        break;
                    case PackageKind.BackpackAssets:
                        state.BackpackAssetsSha256 = effectiveSig;
                        break;
                }

                SaveInstalledState(targetDir, state);
                progress?.Report(new InstallProgress($"{label}已就绪", (i + 1) * stepWeight, "部署完成"));
            }

            if (options.CreateDesktopShortcut)
            {
                progress?.Report(new InstallProgress("正在创建快捷方式", 94, "正在生成桌面图标..."));
                CreateDesktopShortcut(targetDir);
            }

            if (options.CreateStartMenuShortcut && OperatingSystem.IsWindows())
            {
                progress?.Report(new InstallProgress("正在创建快捷方式", 97, "正在生成开始菜单快捷方式..."));
                WindowsInstallation.CreateShortcut(targetDir, Environment.SpecialFolder.Programs);
            }

            progress?.Report(new InstallProgress("安装完成", 100, $"BetterPetitPlanet v{manifest.Version.TrimStart('v', 'V')} 已就绪"));
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    public static void ExtractArchiveSafely(
        string zipPath,
        string extractRootDirectory,
        string appRootDirectory,
        PackageKind kind)
    {
        var normalizedExtractRoot = Path.GetFullPath(extractRootDirectory);
        var normalizedAppRoot = Path.GetFullPath(appRootDirectory);
        var extractRootWithSep = normalizedExtractRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                 + Path.DirectorySeparatorChar;
        var appRootWithSep = normalizedAppRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                             + Path.DirectorySeparatorChar;

        Directory.CreateDirectory(normalizedExtractRoot);

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) ||
                entry.FullName.EndsWith('/') ||
                entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(normalizedExtractRoot, entry.FullName));
            if (!destinationPath.StartsWith(extractRootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"压缩包包含非法路径：{entry.FullName}");
            }

            // Protect user configuration and runtime data from ever being overwritten.
            if (destinationPath.StartsWith(appRootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                var relToApp = destinationPath[appRootWithSep.Length..].Replace('\\', '/');
                if (IsProtectedUserPath(relToApp, kind))
                {
                    continue;
                }
            }

            var parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            ExtractEntryWithLockRetry(entry, destinationPath);
        }
    }

    public static bool IsProtectedUserPath(string relativePathSlash, PackageKind kind)
    {
        foreach (var prefix in ProtectedPrefixes)
        {
            if (relativePathSlash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // App and RuntimeBase packages must never overwrite separately managed assets or user songs/skins.
        if (kind is PackageKind.App or PackageKind.RuntimeBase)
        {
            if (relativePathSlash.StartsWith("data/songs/", StringComparison.OrdinalIgnoreCase) ||
                relativePathSlash.StartsWith("data/music-skins/", StringComparison.OrdinalIgnoreCase) ||
                relativePathSlash.StartsWith("Assets/Models/Ocr/", StringComparison.OrdinalIgnoreCase) ||
                relativePathSlash.StartsWith("app/Assets/Models/Ocr/", StringComparison.OrdinalIgnoreCase) ||
                relativePathSlash.StartsWith("Assets/Models/Yolo/", StringComparison.OrdinalIgnoreCase) ||
                relativePathSlash.StartsWith("app/Assets/Models/Yolo/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task DeployMultiFileAssetAsync(
        PackageAsset parentAsset,
        string label,
        string extractRoot,
        string targetDir,
        string stagingDir,
        double basePercent,
        double stepWeight,
        string? manifestBaseDirectory,
        InstallOptions options,
        IEnumerable<string>? manifestMirrors,
        IProgress<InstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var files = parentAsset.Files!;
        var fileWeight = stepWeight / files.Count;

        for (var j = 0; j < files.Count; j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = files[j];
            var rel = string.IsNullOrWhiteSpace(file.RelativePath) ? file.FileName : file.RelativePath;
            var fileBasePercent = basePercent + j * fileWeight;
            var destinationPath = ResolveSafeSubPath(extractRoot, rel);

            // Skip re-downloading an individual file if it already exists with matching SHA-256.
            if (File.Exists(destinationPath) && !string.IsNullOrWhiteSpace(file.Sha256))
            {
                var existingHash = await PackageDownloader.ComputeSha256Async(destinationPath, cancellationToken).ConfigureAwait(false);
                if (string.Equals(existingHash, file.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report(new InstallProgress($"{label} ({file.FileName})", fileBasePercent + fileWeight, "本地校验一致，跳过下载"));
                    continue;
                }
            }

            var tempFileName = $"{j}_{Path.GetFileName(rel)}";
            var stagedFile = Path.Combine(stagingDir, tempFileName);
            var singleAsset = new PackageAsset
            {
                FileName = file.FileName,
                Url = file.Url,
                Sha256 = file.Sha256,
                SizeBytes = file.SizeBytes
            };

            var downloadProgress = new Progress<DownloadProgress>(dp =>
            {
                var overall = fileBasePercent + (dp.Percentage / 100.0) * (fileWeight * 0.85);
                var sizeText = dp.TotalBytes > 0
                    ? $"{file.FileName} · {FormatBytes(dp.BytesReceived)} / {FormatBytes(dp.TotalBytes)}"
                    : $"{file.FileName} · {FormatBytes(dp.BytesReceived)}";
                progress?.Report(new InstallProgress($"正在下载{label}", overall, sizeText));
            });

            progress?.Report(new InstallProgress($"正在下载{label}", fileBasePercent, $"连接下载源 ({file.FileName})..."));
            await _downloader.DownloadPackageAsync(
                singleAsset,
                stagedFile,
                $"{label} ({file.FileName})",
                manifestBaseDirectory,
                options.UseMirror,
                options.CustomMirror,
                manifestMirrors,
                downloadProgress,
                cancellationToken).ConfigureAwait(false);

            progress?.Report(new InstallProgress($"正在部署{label}", fileBasePercent + fileWeight * 0.9, $"正在写入 {file.FileName}..."));
            DeployRawFileSafely(stagedFile, extractRoot, rel);
        }
    }

    private static string ResolveSafeSubPath(string extractRoot, string relativePath)
    {
        var normalizedRoot = Path.GetFullPath(extractRoot);
        var rootWithSep = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
        var destinationPath = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));
        if (!destinationPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"资源文件包含非法路径：{relativePath}");
        }

        return destinationPath;
    }

    private static void DeployRawFileSafely(string stagedFilePath, string extractRoot, string relativePath)
    {
        var destinationPath = ResolveSafeSubPath(extractRoot, relativePath);
        var parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.Copy(stagedFilePath, destinationPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(250 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 3)
            {
                Thread.Sleep(250 * (attempt + 1));
            }
        }

        if (File.Exists(destinationPath))
        {
            var oldPath = destinationPath + ".old";
            try
            {
                if (File.Exists(oldPath)) File.Delete(oldPath);
                File.Move(destinationPath, oldPath);
            }
            catch
            {
                // Let File.Copy throw the real error if move fails.
            }
        }

        File.Copy(stagedFilePath, destinationPath, overwrite: true);
    }

    public static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                return;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(timeout);
            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timeout reached; proceed with lock-safe replacement.
        }
    }

    public static void CreateDesktopShortcut(string targetDirectory)
    {
        if (OperatingSystem.IsWindows())
            WindowsInstallation.CreateShortcut(targetDirectory, Environment.SpecialFolder.DesktopDirectory);
    }

    private static void ExtractEntryWithLockRetry(ZipArchiveEntry entry, string destinationPath)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                entry.ExtractToFile(destinationPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(250 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 3)
            {
                Thread.Sleep(250 * (attempt + 1));
            }
        }

        // Last resort: rename locked file to .old so Windows lets us drop the new binary.
        if (File.Exists(destinationPath))
        {
            var oldPath = destinationPath + ".old";
            try
            {
                if (File.Exists(oldPath))
                {
                    File.Delete(oldPath);
                }
                File.Move(destinationPath, oldPath);
            }
            catch
            {
                // If move also fails, let ExtractToFile throw the real error.
            }
        }

        entry.ExtractToFile(destinationPath, overwrite: true);
    }

    private static void CleanupStaleOldFiles(string targetDirectory)
    {
        try
        {
            foreach (var oldFile in Directory.EnumerateFiles(targetDirectory, "*.old", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(oldFile);
                }
                catch
                {
                    // Still locked; will be cleaned next time.
                }
            }
        }
        catch
        {
            // Ignore enumeration errors.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }
}
