namespace BetterPetitPlanet.Integrations.Update;

public sealed record InstallOptions(
    bool HotDataOnly = false,
    bool IncludeOCRModels = true,
    bool IncludeYOLOModels = true,
    bool IncludeSongs = true,
    bool IncludeMusicSkins = true,
    bool UseMirrors = true,
    string? CustomMirror = null,
    string? CurrentAppVersion = null,
    bool IncludeBackpackAssets = true);

public enum InstallStage { Downloading, Validating, Applying, VerifyingStartup, Complete }
public sealed record InstallProgress(InstallStage Stage, double Percentage, PackageKind? Package = null);
public sealed record InstallResult(InstalledState State, IReadOnlyList<PackageKind> AppliedPackages);

public sealed class InstallApplier(AppPathResolver paths, PackageDownloader downloader, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public InstalledState LoadInstalledState()
    {
        new UpdateJournalStore(paths).RecoverBeforeRead();
        string file = paths.InstalledStateFilePath;
        string legacy = paths.ConfigPath("install-state.json");
        UpdateFilePaths.EnsureNoReparsePoints(file);
        UpdateFilePaths.EnsureNoReparsePoints(legacy);
        return JSONStorage.Read<InstalledState>(file) ?? JSONStorage.Read<InstalledState>(legacy) ?? new();
    }

    public async Task<InstallResult> ApplyManifestAsync(
        FetchedManifest release, InstallOptions? options = null, IProgress<InstallProgress>? progress = null,
        Func<CancellationToken, Task>? verifyStartup = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        var transaction = new UpdateTransaction(paths);
        using var gate = transaction.AcquireLock();
        transaction.Recover();

        InstalledState state = LoadInstalledState();
        var manifest = release.Manifest;
        var plan = Plan(manifest, state, options, paths);
        if (plan.Count == 0)
            return new(state, []);

        try
        {
            var downloaded = new List<DownloadedPackage>(plan.Count);
            for (int i = 0; i < plan.Count; i++)
            {
                var (kind, asset) = plan[i];
                int index = i;
                if (asset.HasMultiFilePayload)
                {
                    var stagedFiles = new List<(string RelativeTarget, string? DownloadedFile)>(asset.Files!.Count);
                    string prefix = FormatTargetPrefix(asset.TargetSubPath);
                    for (int f = 0; f < asset.Files.Count; f++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var file = asset.Files[f];
                        string relative = prefix + UpdateFilePaths.NormalizeRelative(file.EffectiveRelativePath);
                        string existingPath = paths.AppPath(relative);
                        if (await PackageDownloader.HasMatchingDigestAsync(existingPath, file.SHA256, cancellationToken)
                            .ConfigureAwait(false))
                        {
                            double donePct = 65 * (index + (f + 1.0) / asset.Files.Count) / plan.Count;
                            progress?.Report(new(InstallStage.Downloading, donePct, kind));
                            stagedFiles.Add((relative, null));
                            continue;
                        }

                        int fileIndex = f;
                        int fileCount = asset.Files.Count;
                        var fileProgress = new ForwardProgress<DownloadProgress>(p =>
                        {
                            double fraction = (fileIndex + p.Percentage / 100.0) / fileCount;
                            progress?.Report(new(InstallStage.Downloading, 65 * (index + fraction) / plan.Count, kind));
                        });
                        string stagedName = Path.GetFileName(relative);
                        string downloadedPath = await downloader.DownloadFileAsync(
                            file, $"transaction/downloads/{kind}/{f}_{stagedName}",
                            release.Location, options.UseMirrors, options.CustomMirror, manifest.Mirrors, fileProgress,
                            cancellationToken).ConfigureAwait(false);
                        stagedFiles.Add((relative, downloadedPath));
                    }
                    downloaded.Add(new(ArchivePath: null, RawFiles: stagedFiles));
                }
                else
                {
                    var downloadProgress = new ForwardProgress<DownloadProgress>(p =>
                        progress?.Report(new(InstallStage.Downloading, 65 * (index + p.Percentage / 100) / plan.Count, kind)));
                    string fileName = string.IsNullOrWhiteSpace(asset.FileName) ? $"{kind}.zip" : Path.GetFileName(asset.FileName);
                    string localPath = await downloader.DownloadPackageAsync(asset, $"transaction/downloads/{kind}_{fileName}",
                        release.Location, options.UseMirrors, options.CustomMirror, manifest.Mirrors, downloadProgress,
                        cancellationToken).ConfigureAwait(false);
                    if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        downloaded.Add(new(ArchivePath: localPath, RawFiles: null));
                    }
                    else
                    {
                        string relative = FormatTargetPrefix(asset.TargetSubPath) + UpdateFilePaths.NormalizeRelative(fileName);
                        downloaded.Add(new(ArchivePath: null, RawFiles: [(relative, localPath)]));
                    }
                }
            }

            var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = new List<string>();
            var dataTargets = new List<string>();
            for (int i = 0; i < plan.Count; i++)
            {
                var (kind, asset) = plan[i];
                var installedFiles = new List<string>();
                progress?.Report(new(InstallStage.Validating, 65 + 20.0 * i / plan.Count, kind));

                string? SelectTarget(string relative)
                {
                    if (!UpdatePaths.IsAllowed(relative, kind, manifest.SchemaVersion))
                    {
                        if (kind == PackageKind.DataPack && !UpdateFilePaths.IsProtected(relative))
                            throw new InvalidDataException("Update.InvalidDataPack");
                        return null;
                    }

                    string target = UpdatePaths.IsUpdaterFile(relative) && kind is PackageKind.App or PackageKind.RuntimeBase
                        ? $"{UpdateFilePaths.PendingUpdaterDirectory}/{relative}" : relative;
                    string destination = paths.AppPath(target);
                    UpdateFilePaths.EnsureNoReparsePoints(destination);
                    if (kind is PackageKind.Songs or PackageKind.MusicSkins &&
                        UpdateFilePaths.GetAttributes(destination).HasValue)
                        return null;
                    if (!uniquePaths.Add(target))
                        throw new InvalidDataException("Update.OverlappingPackages");
                    (UpdatePaths.IsDataPackPath(target) ? dataTargets : targets).Add(target);
                    installedFiles.Add(relative);
                    return target;
                }

                var payload = downloaded[i];
                if (payload.ArchivePath is { } archivePath)
                {
                    await ZIPPackage.StageAsync(archivePath, asset, transaction.Payload, SelectTarget, cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (payload.RawFiles is { } rawFiles)
                {
                    foreach (var (relative, sourcePath) in rawFiles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (sourcePath is null)
                        {
                            // Verified unchanged file already present on disk; still enforce allowlist & record ownership.
                            if (!UpdatePaths.IsAllowed(relative, kind, manifest.SchemaVersion))
                                throw new InvalidDataException("Update.InvalidPackage");
                            if (!uniquePaths.Add(relative))
                                throw new InvalidDataException("Update.OverlappingPackages");
                            installedFiles.Add(relative);
                            continue;
                        }

                        if (SelectTarget(relative) is not { } target)
                            throw new InvalidDataException("Update.InvalidPackage");
                        string stageDest = transaction.Payload.AppPath(target);
                        UpdateFilePaths.EnsureNoReparsePoints(stageDest);
                        Directory.CreateDirectory(Path.GetDirectoryName(stageDest)!);
                        File.Move(sourcePath, stageDest, overwrite: true);
                    }
                }

                state = state.WithPackage(kind, asset.ComputeEffectiveDigest(), manifest.Version).WithFiles(kind, installedFiles);
            }

            Guid? generation = dataTargets.Count == 0 ? null :
                await transaction.StageDataPackAsync(state.DataPackGeneration, dataTargets, cancellationToken).ConfigureAwait(false);
            state = state with { UpdatedAt = _clock.GetUtcNow(), DataPackGeneration = generation ?? state.DataPackGeneration };
            JSONStorage.Write(transaction.Payload.AppPath(AppPathResolver.InstalledStateRelativePath), state);
            targets.Add(AppPathResolver.InstalledStateRelativePath);

            progress?.Report(new(InstallStage.Applying, 85));
            Func<CancellationToken, Task>? verify = null;
            if (verifyStartup is not null && plan.Any(item => item.Kind is PackageKind.App or PackageKind.RuntimeBase))
            {
                verify = token =>
                {
                    progress?.Report(new(InstallStage.VerifyingStartup, 95));
                    return verifyStartup(token);
                };
            }
            await transaction.ApplyAsync(targets, verify, cancellationToken, generation).ConfigureAwait(false);
            progress?.Report(new(InstallStage.Complete, 100));
            return new(state, plan.Select(item => item.Kind).ToArray());
        }
        finally
        {
            paths.InvalidateDataSnapshot();
            transaction.CleanIfComplete();
        }
    }

    private static string FormatTargetPrefix(string? targetSubPath) =>
        string.IsNullOrWhiteSpace(targetSubPath)
            ? ""
            : UpdateFilePaths.NormalizeRelative(targetSubPath.TrimEnd('/', '\\')) + "/";

    private sealed record DownloadedPackage(
        string? ArchivePath,
        IReadOnlyList<(string RelativeTarget, string? DownloadedFile)>? RawFiles);

    internal static IReadOnlyList<(PackageKind Kind, PackageAsset Asset)> Plan(
        ReleaseManifest manifest, InstalledState state, InstallOptions options, AppPathResolver paths)
    {
        string current = SemanticVersionComparer.IsNewer(options.CurrentAppVersion, state.AppVersion)
            ? options.CurrentAppVersion! : state.AppVersion;
        int comparison = SemanticVersionComparer.Compare(manifest.Version, current);
        bool updateApp = !options.HotDataOnly && comparison >= 0 && manifest.Packages.App is { } app &&
            (comparison > 0 || Changed((PackageKind.App, app)));
        var effectiveVersion = updateApp ? manifest.Version : current;
        bool compatible = string.IsNullOrWhiteSpace(manifest.MinCompatibleAppVersion) ||
            SemanticVersionComparer.Compare(effectiveVersion, manifest.MinCompatibleAppVersion) >= 0;

        return manifest.Packages.Enumerate().Where(item => item.Kind switch
        {
            PackageKind.App => updateApp,
            PackageKind.DataPack => compatible && Changed(item),
            _ when options.HotDataOnly => false,
            PackageKind.OCRModels => compatible && options.IncludeOCRModels && Changed(item),
            PackageKind.YOLOModels => compatible && options.IncludeYOLOModels && Changed(item),
            PackageKind.Songs => options.IncludeSongs && Changed(item),
            PackageKind.MusicSkins => options.IncludeMusicSkins && Changed(item),
            PackageKind.BackpackAssets => options.IncludeBackpackAssets && Changed(item),
            PackageKind.RuntimeBase => comparison >= 0 && Changed(item),
            _ => false
        }).ToArray();

        bool Changed((PackageKind Kind, PackageAsset Asset) item) =>
            !SameDigest(state.GetSHA256(item.Kind), item.Asset.ComputeEffectiveDigest()) ||
            InstalledPackageFiles.Missing(paths, state, item.Kind, item.Asset);
    }

    private static bool SameDigest(string? installed, string? remote) =>
        PackageDownloader.IsSHA256(installed) && string.Equals(installed, remote, StringComparison.OrdinalIgnoreCase);

    // Progress is forwarded inline to preserve the ordering of stages.
    private sealed class ForwardProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
