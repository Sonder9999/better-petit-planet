using System.Text.Json;

namespace BetterPetitPlanet.Core;

public sealed class AppPathResolver
{
    public const string InstalledStateRelativePath = "data/state/installed-state.json";
    private static readonly JsonSerializerOptions JSONOptions = new(JsonSerializerDefaults.Web);
    private readonly object _dataGate = new();
    private long _nextRevisionCheck = -1;
    private AppDataSnapshot? _data;

    public AppPathResolver()
        : this(ResolveDefaultInstallRoot(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("BPP_INSTALL_ROOT")),
            ResolveDefaultAppDirectory(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("BPP_INSTALL_ROOT"))) { }

    public AppPathResolver(string baseDirectory)
        : this(baseDirectory, ResolveNestedAppDirectory(baseDirectory)) { }

    public AppPathResolver(string baseDirectory, string appDirectory)
    {
        BaseDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        AppDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
    }

    public string BaseDirectory { get; }
    public string AppDirectory { get; }
    public bool IsNestedLayout => !string.Equals(BaseDirectory, AppDirectory, StringComparison.OrdinalIgnoreCase);
    public string ConfigDirectory => Path.Combine(BaseDirectory, "config");
    public string DataDirectory => Path.Combine(BaseDirectory, "data");
    public string AssetsDirectory => Directory.Exists(Path.Combine(AppDirectory, "Assets")) ||
        (IsNestedLayout && !Directory.Exists(Path.Combine(BaseDirectory, "Assets")))
        ? Path.Combine(AppDirectory, "Assets")
        : Path.Combine(BaseDirectory, "Assets");
    public string BackpackAssetsDirectory
    {
        get
        {
            string local = DataPath("backpack_assets");
            if (Directory.Exists(local)) return local;
            string bundled = Path.Combine(AppDirectory, "data", "backpack_assets");
            if (Directory.Exists(bundled)) return bundled;
            for (var dir = new DirectoryInfo(AppDirectory); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "BetterPetitPlanet.slnx")))
                    return Path.Combine(dir.FullName, "data", "backpack_assets");
            return local;
        }
    }

    public string ConfigFilePath => ConfigPath("config.json");
    public string InstalledStateFilePath => AppPath(InstalledStateRelativePath);

    internal static string ResolveDefaultInstallRoot(string processBaseDirectory, string? envOverride)
    {
        string trimmedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(processBaseDirectory));
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            try
            {
                string fullEnv = Path.TrimEndingDirectorySeparator(Path.GetFullPath(envOverride));
                if (Directory.Exists(fullEnv))
                    return fullEnv;
            }
            catch
            {
                // Ignore malformed environment override.
            }
        }

        if (string.Equals(Path.GetFileName(trimmedBase), "app", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(trimmedBase);
            if (!string.IsNullOrWhiteSpace(parent) &&
                (File.Exists(Path.Combine(parent, "BetterPetitPlanet.exe")) ||
                 File.Exists(Path.Combine(parent, "Uninstall.exe")) ||
                 Directory.Exists(Path.Combine(parent, "config")) ||
                 Directory.Exists(Path.Combine(parent, "data"))))
                return parent;
        }

        return trimmedBase;
    }

    internal static string ResolveDefaultAppDirectory(string processBaseDirectory, string? envOverride)
    {
        string trimmedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(processBaseDirectory));
        string installRoot = ResolveDefaultInstallRoot(trimmedBase, envOverride);
        if (!string.Equals(installRoot, trimmedBase, StringComparison.OrdinalIgnoreCase))
            return trimmedBase;
        return ResolveNestedAppDirectory(installRoot);
    }

    private static string ResolveNestedAppDirectory(string rootDirectory)
    {
        string trimmedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        string nested = Path.Combine(trimmedRoot, "app");
        if (Directory.Exists(nested) &&
            (File.Exists(Path.Combine(nested, "BetterPetitPlanet.App.dll")) ||
             File.Exists(Path.Combine(nested, "BetterPetitPlanet.App.exe")) ||
             File.Exists(Path.Combine(nested, "BetterPetitPlanet.dll"))))
            return nested;
        return trimmedRoot;
    }

    /// <summary>Captures the published generation for an entire asset load.</summary>
    public AppDataSnapshot GetDataSnapshot(bool refresh = false)
    {
        if (!refresh && Environment.TickCount64 < Volatile.Read(ref _nextRevisionCheck) &&
            !File.Exists(UpdatePath(UpdateFilePaths.PendingJournal)))
            return Volatile.Read(ref _data)!;

        lock (_dataGate)
        {
            new UpdateJournalStore(this).RecoverBeforeRead();
            Guid? generation = ReadDataPackGeneration();
            if (_data is null || _data.Generation != generation)
                Volatile.Write(ref _data, new AppDataSnapshot(this, generation));
            Volatile.Write(ref _nextRevisionCheck, Environment.TickCount64 + 1000);
            return _data;
        }
    }

    internal void InvalidateDataSnapshot()
    {
        lock (_dataGate)
            Volatile.Write(ref _nextRevisionCheck, -1);
    }

    internal string DataPackDirectory(Guid generation) => StatePath($"data-packs/{generation:N}");

    private Guid? ReadDataPackGeneration()
    {
        try
        {
            using var stream = new FileStream(InstalledStateFilePath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<DataPackPointer>(stream, JSONOptions)?.DataPackGeneration;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private sealed record DataPackPointer(Guid? DataPackGeneration);

    public string AppPath(string relativePath) => Resolve(BaseDirectory, relativePath);
    public string ConfigPath(string relativePath) => Resolve(ConfigDirectory, relativePath);
    public string DataPath(string relativePath) => Resolve(DataDirectory, relativePath);
    public string AssetPath(string relativePath) => Resolve(AssetsDirectory, relativePath);
    public string CachePath(string relativePath) => Resolve(DataPath("cache"), relativePath);
    public string StatePath(string relativePath) => Resolve(DataPath("state"), relativePath);
    public string UpdatePath(string relativePath) => Resolve(CachePath("updates"), relativePath);

    public string ResolveConfiguredPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetFullPath(path, BaseDirectory);
    }

    public IEnumerable<string> TemplateCandidates(string locale, string relativePath, bool includeCommon = true) =>
        GetDataSnapshot(refresh: true).TemplateCandidates(locale, relativePath, includeCommon);

    public IEnumerable<string> GameCacheSearchRoots(string? gameExecutablePath)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local) && Directory.GetParent(local) is { } appData)
        {
            string publisherCache = Path.Combine(appData.FullName, "LocalLow", "miHoYo");
            if (Directory.Exists(publisherCache))
                foreach (string directory in Directory.EnumerateDirectories(publisherCache))
                    yield return directory;
        }
        if (!string.IsNullOrWhiteSpace(gameExecutablePath))
        {
            string gamePath = Path.GetFullPath(gameExecutablePath, BaseDirectory);
            string? directory = File.Exists(gamePath) ? Path.GetDirectoryName(gamePath) : gamePath;
            if (Directory.Exists(directory))
                yield return directory;
        }
    }

    private static string Resolve(string directory, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathRooted(relativePath) || relativePath.Contains(':'))
        {
            throw new ArgumentException("An application-relative path is required.", nameof(relativePath));
        }

        string fullPath = Path.GetFullPath(relativePath, directory);
        string prefix = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(fullPath, directory, comparison) || !fullPath.StartsWith(prefix, comparison))
        {
            throw new ArgumentException("The path must stay inside its application directory.", nameof(relativePath));
        }

        return fullPath;
    }
}
