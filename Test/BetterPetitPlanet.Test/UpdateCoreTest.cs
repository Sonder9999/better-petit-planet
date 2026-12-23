using System.IO.Compression;
using System.Text.Json;
using BetterPetitPlanet.UpdateCore;

namespace BetterPetitPlanet.Test;

public sealed class UpdateCoreTest : IDisposable
{
    private readonly string _tempRoot;

    public UpdateCoreTest()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "BppUpdateTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure in test teardown.
        }
    }

    [Theory]
    [InlineData("0.2.1", "0.2.0", true)]
    [InlineData("v0.3.0", "0.2.0", true)]
    [InlineData("0.2.0", "0.2.0", false)]
    [InlineData("0.1.9", "0.2.0", false)]
    [InlineData("0.2.0", "0.2.0-beta.1", true)]
    [InlineData("0.2.0-beta.1", "0.2.0", false)]
    public void SemanticVersionComparer_ComparesVersionsCorrectly(string candidate, string current, bool expectedNewer)
    {
        Assert.Equal(expectedNewer, SemanticVersionComparer.IsNewer(candidate, current));
    }

    [Fact]
    public void BuildCandidateUrls_IncludesMirrorsBeforeDirectForGitHub()
    {
        var original = ManifestClient.DefaultManifestUrl;
        var candidates = ManifestClient.BuildCandidateUrls(
            original,
            useMirror: true,
            customMirror: "https://custom.mirror",
            manifestMirrors: ["https://ghfast.top/"]);

        Assert.Equal("https://custom.mirror/" + original, candidates[0]);
        Assert.Equal("https://ghfast.top/" + original, candidates[1]);
        Assert.Equal(original, candidates[^1]);
    }

    [Fact]
    public async Task LocalManifest_FullInstallAndUpgrade_PreservesUserConfigAndCustomSongs()
    {
        var distDir = Path.Combine(_tempRoot, "dist");
        var targetDir = Path.Combine(_tempRoot, "install");
        Directory.CreateDirectory(distDir);
        Directory.CreateDirectory(targetDir);

        // Pre-seed existing user config and custom song that must survive upgrade.
        var configDir = Path.Combine(targetDir, "config");
        var customSongDir = Path.Combine(targetDir, "data", "songs", "recorder");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(customSongDir);
        var userConfigPath = Path.Combine(configDir, "config.json");
        var customSongPath = Path.Combine(customSongDir, "my_custom_song.json");
        await File.WriteAllTextAsync(userConfigPath, "{\"General\":{\"ProcessName\":\"CustomGame.exe\"}}");
        await File.WriteAllTextAsync(customSongPath, "{\"title\":\"User Custom Song\"}");

        // Build test zip packages (app.zip intentionally contains a config/config.json to verify protection).
        var appZip = Path.Combine(distDir, "app.zip");
        CreateZip(appZip, new Dictionary<string, string>
        {
            ["BetterPetitPlanet.exe"] = "fake-exe-v0.3.0",
            ["BetterPetitPlanet.dll"] = "fake-dll-v0.3.0",
            ["config/config.json"] = "SHOULD_NOT_OVERWRITE"
        });

        var ocrZip = Path.Combine(distDir, "ocr-models.zip");
        CreateZip(ocrZip, new Dictionary<string, string>
        {
            ["ch_PP-OCRv3_rec_infer.onnx"] = "rec-model-bytes",
            ["ch_PP-OCRv3_det_infer.onnx"] = "det-model-bytes"
        });

        var songsZip = Path.Combine(distDir, "songs.zip");
        CreateZip(songsZip, new Dictionary<string, string>
        {
            ["recorder/dao_xiang.json"] = "{\"title\":\"Dao Xiang\"}"
        });

        var manifest = new ReleaseManifest
        {
            Version = "0.3.0",
            Tag = "v0.3.0",
            PublishedAt = DateTimeOffset.UtcNow,
            ReleaseNotes = "Test release",
            Packages = new ReleasePackages
            {
                App = new PackageAsset
                {
                    FileName = "app.zip",
                    Url = "app.zip",
                    Sha256 = await PackageDownloader.ComputeSha256Async(appZip),
                    SizeBytes = new FileInfo(appZip).Length,
                    Version = "0.3.0",
                    TargetSubPath = ""
                },
                OcrModels = new PackageAsset
                {
                    FileName = "ocr-models.zip",
                    Url = "ocr-models.zip",
                    Sha256 = await PackageDownloader.ComputeSha256Async(ocrZip),
                    SizeBytes = new FileInfo(ocrZip).Length,
                    Version = "ppocr-v3",
                    TargetSubPath = "Assets/Models/Ocr"
                },
                Songs = new PackageAsset
                {
                    FileName = "songs.zip",
                    Url = "songs.zip",
                    Sha256 = await PackageDownloader.ComputeSha256Async(songsZip),
                    SizeBytes = new FileInfo(songsZip).Length,
                    Version = "0.3.0",
                    TargetSubPath = "data/songs"
                }
            }
        };

        var manifestPath = Path.Combine(distDir, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest));

        var client = new ManifestClient();
        var check = await client.CheckForUpdateAsync("0.2.0", manifestPath, useMirror: false);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, check.Status);
        Assert.NotNull(check.Manifest);

        var applier = new InstallApplier();
        await applier.ApplyManifestAsync(
            check.Manifest!,
            new InstallOptions(targetDir, InstallOcrModels: true, InstallSongs: true, InstallMusicSkins: false, CreateDesktopShortcut: false),
            manifestBaseDirectory: distDir);

        // Verify new app binaries, OCR models, and built-in song were deployed.
        Assert.Equal("fake-exe-v0.3.0", await File.ReadAllTextAsync(Path.Combine(targetDir, "BetterPetitPlanet.exe")));
        Assert.True(File.Exists(Path.Combine(targetDir, "Assets", "Models", "Ocr", "ch_PP-OCRv3_rec_infer.onnx")));
        Assert.True(File.Exists(Path.Combine(targetDir, "Assets", "Models", "Ocr", "ch_PP-OCRv3_det_infer.onnx")));
        Assert.True(File.Exists(Path.Combine(targetDir, "data", "songs", "recorder", "dao_xiang.json")));

        // Verify user config and user custom song were preserved untouched.
        Assert.Equal("{\"General\":{\"ProcessName\":\"CustomGame.exe\"}}", await File.ReadAllTextAsync(userConfigPath));
        Assert.Equal("{\"title\":\"User Custom Song\"}", await File.ReadAllTextAsync(customSongPath));

        // Verify install-state.json skips unchanged OCR models on subsequent update.
        var state = InstallApplier.LoadInstalledState(targetDir);
        Assert.Equal("0.3.0", state.AppVersion);
        Assert.False(InstallApplier.ShouldDownloadComponent(
            PackageKind.OcrModels, check.Manifest!.Packages.OcrModels, state, targetDir));
    }

    [Fact]
    public async Task RuntimeBase_InstalledOnceAndSkippedOnIncrementalPatch()
    {
        var distDir = Path.Combine(_tempRoot, "dist_rt");
        var targetDir = Path.Combine(_tempRoot, "install_rt");
        Directory.CreateDirectory(distDir);
        Directory.CreateDirectory(targetDir);

        var rtZip = Path.Combine(distDir, "runtime-base.zip");
        CreateZip(rtZip, new Dictionary<string, string>
        {
            ["coreclr.dll"] = "fake-coreclr-bytes",
            ["onnxruntime.dll"] = "fake-onnx-bytes"
        });

        var patchZip = Path.Combine(distDir, "app-patch.zip");
        CreateZip(patchZip, new Dictionary<string, string>
        {
            ["BetterPetitPlanet.exe"] = "fake-app-v0.3.0"
        });

        var manifest = new ReleaseManifest
        {
            Version = "0.3.0",
            Tag = "v0.3.0",
            Packages = new ReleasePackages
            {
                RuntimeBase = new PackageAsset
                {
                    FileName = "runtime-base.zip",
                    Url = "runtime-base.zip",
                    Sha256 = await PackageDownloader.ComputeSha256Async(rtZip),
                    SizeBytes = new FileInfo(rtZip).Length,
                    Version = "net8-rt-1"
                },
                App = new PackageAsset
                {
                    FileName = "app-patch.zip",
                    Url = "app-patch.zip",
                    Sha256 = await PackageDownloader.ComputeSha256Async(patchZip),
                    SizeBytes = new FileInfo(patchZip).Length,
                    Version = "0.3.0"
                }
            }
        };

        var applier = new InstallApplier();
        await applier.ApplyManifestAsync(
            manifest,
            new InstallOptions(targetDir, InstallOcrModels: false, InstallSongs: false, InstallMusicSkins: false),
            manifestBaseDirectory: distDir);

        Assert.True(File.Exists(Path.Combine(targetDir, "coreclr.dll")));
        Assert.Equal("fake-app-v0.3.0", await File.ReadAllTextAsync(Path.Combine(targetDir, "BetterPetitPlanet.exe")));

        var state = InstallApplier.LoadInstalledState(targetDir);
        Assert.Equal(manifest.Packages.RuntimeBase!.Sha256, state.RuntimeBaseSha256);
        Assert.False(InstallApplier.ShouldDownloadComponent(
            PackageKind.RuntimeBase, manifest.Packages.RuntimeBase, state, targetDir));
    }

    [Fact]
    public async Task RawMultiFileModels_DeployDirectlyWithoutZipAndSkipWhenUnchanged()
    {
        var distDir = Path.Combine(_tempRoot, "dist_raw_models");
        var targetDir = Path.Combine(_tempRoot, "install_raw_models");
        Directory.CreateDirectory(distDir);
        Directory.CreateDirectory(targetDir);

        var detFile = Path.Combine(distDir, "ch_PP-OCRv3_det_infer.onnx");
        var recFile = Path.Combine(distDir, "ch_PP-OCRv3_rec_infer.onnx");
        var fishFile = Path.Combine(distDir, "fishing_v5.onnx");
        var treeFile = Path.Combine(distDir, "tree_v2.onnx");
        await File.WriteAllTextAsync(detFile, "raw-det-onnx-bytes");
        await File.WriteAllTextAsync(recFile, "raw-rec-onnx-bytes");
        await File.WriteAllTextAsync(fishFile, "raw-fishing-v5-onnx-bytes");
        await File.WriteAllTextAsync(treeFile, "raw-tree-v2-onnx-bytes");

        var manifest = new ReleaseManifest
        {
            Version = "0.8.0",
            Tag = "v0.8.0",
            Packages = new ReleasePackages
            {
                OcrModels = new PackageAsset
                {
                    Version = "ppocr-v3",
                    TargetSubPath = "app/Assets/Models/Ocr",
                    Files =
                    [
                        new PackageFileAsset
                        {
                            FileName = "ch_PP-OCRv3_det_infer.onnx",
                            Url = "ch_PP-OCRv3_det_infer.onnx",
                            Sha256 = await PackageDownloader.ComputeSha256Async(detFile),
                            SizeBytes = new FileInfo(detFile).Length,
                            RelativePath = "ch_PP-OCRv3_det_infer.onnx"
                        },
                        new PackageFileAsset
                        {
                            FileName = "ch_PP-OCRv3_rec_infer.onnx",
                            Url = "ch_PP-OCRv3_rec_infer.onnx",
                            Sha256 = await PackageDownloader.ComputeSha256Async(recFile),
                            SizeBytes = new FileInfo(recFile).Length,
                            RelativePath = "ch_PP-OCRv3_rec_infer.onnx"
                        }
                    ]
                },
                YoloModels = new PackageAsset
                {
                    Version = "yolo-fishing-v5-tree-v2",
                    TargetSubPath = "app/Assets/Models/Yolo",
                    Files =
                    [
                        new PackageFileAsset
                        {
                            FileName = "fishing_v5.onnx",
                            Url = "fishing_v5.onnx",
                            Sha256 = await PackageDownloader.ComputeSha256Async(fishFile),
                            SizeBytes = new FileInfo(fishFile).Length,
                            RelativePath = "fishing_v5.onnx"
                        },
                        new PackageFileAsset
                        {
                            FileName = "tree_v2.onnx",
                            Url = "tree_v2.onnx",
                            Sha256 = await PackageDownloader.ComputeSha256Async(treeFile),
                            SizeBytes = new FileInfo(treeFile).Length,
                            RelativePath = "tree_v2.onnx"
                        }
                    ]
                }
            }
        };

        var applier = new InstallApplier();
        await applier.ApplyManifestAsync(
            manifest,
            new InstallOptions(targetDir, InstallOcrModels: true, InstallYoloModels: true, InstallSongs: false, InstallMusicSkins: false, InstallBackpackAssets: false),
            manifestBaseDirectory: distDir);

        Assert.Equal("raw-det-onnx-bytes", await File.ReadAllTextAsync(Path.Combine(targetDir, "app", "Assets", "Models", "Ocr", "ch_PP-OCRv3_det_infer.onnx")));
        Assert.Equal("raw-rec-onnx-bytes", await File.ReadAllTextAsync(Path.Combine(targetDir, "app", "Assets", "Models", "Ocr", "ch_PP-OCRv3_rec_infer.onnx")));
        Assert.Equal("raw-fishing-v5-onnx-bytes", await File.ReadAllTextAsync(Path.Combine(targetDir, "app", "Assets", "Models", "Yolo", "fishing_v5.onnx")));
        Assert.Equal("raw-tree-v2-onnx-bytes", await File.ReadAllTextAsync(Path.Combine(targetDir, "app", "Assets", "Models", "Yolo", "tree_v2.onnx")));

        var state = InstallApplier.LoadInstalledState(targetDir);
        Assert.False(InstallApplier.ShouldDownloadComponent(PackageKind.OcrModels, manifest.Packages.OcrModels, state, targetDir));
        Assert.False(InstallApplier.ShouldDownloadComponent(PackageKind.YoloModels, manifest.Packages.YoloModels, state, targetDir));
    }

    [Fact]
    public async Task VerifySha256Async_ThrowsOnTamperedFile()
    {
        var file = Path.Combine(_tempRoot, "tampered.bin");
        await File.WriteAllTextAsync(file, "real-content");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PackageDownloader.VerifySha256Async(file, "0000000000000000000000000000000000000000000000000000000000000000", "测试包"));
    }

    private static void CreateZip(string zipPath, Dictionary<string, string> entries)
    {
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
    }
}
