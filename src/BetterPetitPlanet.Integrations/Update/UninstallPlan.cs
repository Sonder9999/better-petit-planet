using System.Diagnostics;
using System.Text.Json;

namespace BetterPetitPlanet.Integrations.Update;

public sealed class UninstallPlan
{
    public const string RootLauncherExe = "BetterPetitPlanet.exe";
    public const string MainAppExe = "BetterPetitPlanet.App.exe";
    public const string MainAppDll = "BetterPetitPlanet.App.dll";
    public const string LegacyMainDll = "BetterPetitPlanet.dll";
    public const string UninstallExe = "Uninstall.exe";
    public const string LegacyUpdaterExe = "BetterPetitPlanet.Updater.exe";

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> Locales = new(Names)
    {
        "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR",
        "ru", "tr", "zh-Hans", "zh-Hant"
    };

    public string TargetDirectory { get; }
    public bool RemoveUserData { get; }
    public bool IsNestedLayout { get; }
    public string UpdaterPath { get; }
    public string RootExecutablePath { get; }

    public UninstallPlan(string targetDirectory, bool removeUserData = false)
    {
        TargetDirectory = ValidateTarget(targetDirectory, out var isNested, out var updaterPath, out var rootExePath);
        RemoveUserData = removeUserData;
        IsNestedLayout = isNested;
        UpdaterPath = updaterPath;
        RootExecutablePath = rootExePath;
    }

    public static string ValidateTarget(string path) =>
        ValidateTarget(path, out _, out _, out _);

    private static string ValidateTarget(
        string path, out bool isNested, out string updaterPath, out string rootExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Updater.Uninstall.InvalidDirectory");

        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(target)!;
        if (Names.Equals(target, root) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            target.Split(Path.DirectorySeparatorChar).Any(part => part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidOperationException("Updater.Uninstall.RootOrNetworkForbidden");

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if ((!string.IsNullOrEmpty(windows) &&
             target.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
            Enum.GetValues<Environment.SpecialFolder>().Any(folder =>
                Names.Equals(target, Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify))) ||
            Names.Equals(target, Directory.GetParent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))?.FullName) ||
            Names.Equals(target, Path.TrimEndingDirectorySeparator(Path.GetTempPath())))
            throw new InvalidOperationException("Updater.Uninstall.SystemDirectoryForbidden");

        for (var dir = new DirectoryInfo(target); dir is not null; dir = dir.Parent)
        {
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Updater.Uninstall.MissingOrReparse");
        }

        var rootLauncher = new FileInfo(Path.Combine(target, RootLauncherExe));
        var flatAppExe = new FileInfo(Path.Combine(target, MainAppExe));
        if (rootLauncher.Exists && !rootLauncher.Attributes.HasFlag(FileAttributes.ReparsePoint))
            rootExecutablePath = rootLauncher.FullName;
        else if (flatAppExe.Exists && !flatAppExe.Attributes.HasFlag(FileAttributes.ReparsePoint))
            rootExecutablePath = flatAppExe.FullName;
        else
            throw new InvalidOperationException("Updater.Uninstall.MissingExecutable");

        var uninstallFile = new FileInfo(Path.Combine(target, UninstallExe));
        var legacyUpdaterFile = new FileInfo(Path.Combine(target, LegacyUpdaterExe));
        if (uninstallFile.Exists && !uninstallFile.Attributes.HasFlag(FileAttributes.ReparsePoint))
            updaterPath = uninstallFile.FullName;
        else if (legacyUpdaterFile.Exists && !legacyUpdaterFile.Attributes.HasFlag(FileAttributes.ReparsePoint))
            updaterPath = legacyUpdaterFile.FullName;
        else
            throw new InvalidOperationException("Updater.Uninstall.MissingUninstaller");

        var nestedAppDir = new DirectoryInfo(Path.Combine(target, "app"));
        bool hasNestedDll = nestedAppDir.Exists && !nestedAppDir.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            (ValidFile(Path.Combine(nestedAppDir.FullName, MainAppDll)) ||
             ValidFile(Path.Combine(nestedAppDir.FullName, LegacyMainDll)));
        bool hasFlatDll = ValidFile(Path.Combine(target, MainAppDll)) || ValidFile(Path.Combine(target, LegacyMainDll));

        if (hasNestedDll)
            isNested = true;
        else if (hasFlatDll)
            isNested = false;
        else
            throw new InvalidOperationException("Updater.Uninstall.MissingPayload");

        return target;
    }

    private static bool ValidFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    public async Task WaitForExitAsync(int waitPid, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            if (waitPid > 0)
                await WaitForPidAsync(waitPid, deadline.Token).ConfigureAwait(false);
            while (IsAppRunning())
                await Task.Delay(300, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Updater.Uninstall.ExitTimeout");
        }
    }

    private static async Task WaitForPidAsync(int pid, CancellationToken ct)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (process.HasExited) { }
        }
    }

    private bool IsAppRunning()
    {
        string[] candidates =
        [
            Path.Combine(TargetDirectory, RootLauncherExe),
            Path.Combine(TargetDirectory, MainAppExe),
            Path.Combine(TargetDirectory, "app", MainAppExe),
            Path.Combine(TargetDirectory, "app", RootLauncherExe)
        ];

        foreach (string processName in new[] { "BetterPetitPlanet.App", "BetterPetitPlanet" })
        {
            var processes = Process.GetProcessesByName(processName);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (!process.HasExited && process.MainModule?.FileName is { } fileName &&
                            candidates.Any(candidate => Names.Equals(fileName, candidate)))
                            return true;
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        return false;
    }

    public void RemoveFiles(Action? beforeRemovingBinaries = null)
    {
        ValidateTarget(TargetDirectory);
        if (IsAppRunning())
            throw new InvalidOperationException("Updater.Uninstall.AppStillRunning");

        var root = new DirectoryInfo(TargetDirectory);
        var activeUpdaterName = Path.GetFileName(UpdaterPath);
        var activeRootExeName = Path.GetFileName(RootExecutablePath);
        var packageFiles = GetPackageFiles();

        foreach (var file in root.GetFiles())
        {
            var name = file.Name;
            if (Names.Equals(name, activeRootExeName) || Names.Equals(name, activeUpdaterName) ||
                (!IsNestedLayout && (Names.Equals(name, MainAppDll) || Names.Equals(name, LegacyMainDll) ||
                    Names.Equals(name, "BetterPetitPlanet.App.deps.json") || Names.Equals(name, "BetterPetitPlanet.deps.json"))))
                continue;

            if (name.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (packageFiles.Contains(name))
                file.Delete();
        }

        foreach (var dir in root.GetDirectories())
        {
            if (Names.Equals(dir.Name, "Assets") || Names.Equals(dir.Name, "runtimes") || Names.Equals(dir.Name, "Updater") ||
                (RemoveUserData && (Names.Equals(dir.Name, "config") || Names.Equals(dir.Name, "data"))))
            {
                dir.Delete(recursive: true);
            }
            else if (Locales.Contains(dir.Name) && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var resource in dir.GetFiles("*.resources.dll"))
                    resource.Delete();
                if (!dir.EnumerateFileSystemInfos().Any())
                    dir.Delete();
            }
        }

        beforeRemovingBinaries?.Invoke();

        if (IsNestedLayout)
        {
            var appDir = new DirectoryInfo(Path.Combine(TargetDirectory, "app"));
            if (appDir.Exists && !appDir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                appDir.Delete(recursive: true);
        }
        else
        {
            foreach (string marker in new[]
            {
                "BetterPetitPlanet.App.deps.json", "BetterPetitPlanet.deps.json",
                MainAppDll, LegacyMainDll
            })
            {
                string markerPath = Path.Combine(TargetDirectory, marker);
                if (File.Exists(markerPath)) File.Delete(markerPath);
            }
        }

        if (File.Exists(RootExecutablePath))
            File.Delete(RootExecutablePath);
    }

    private HashSet<string> GetPackageFiles()
    {
        var files = new HashSet<string>(Names)
        {
            RootLauncherExe, MainAppExe, MainAppDll, LegacyMainDll, UninstallExe, LegacyUpdaterExe,
            "BetterPetitPlanet.App.runtimeconfig.json", "BetterPetitPlanet.App.deps.json",
            "BetterPetitPlanet.runtimeconfig.json", "BetterPetitPlanet.deps.json",
            "BetterPetitPlanet.Updater.dll", "BetterPetitPlanet.Updater.runtimeconfig.json", "BetterPetitPlanet.Updater.deps.json",
            "BetterPetitPlanet.Core.dll", "BetterPetitPlanet.Capture.dll", "BetterPetitPlanet.Input.dll",
            "BetterPetitPlanet.Perception.dll", "BetterPetitPlanet.Automation.dll", "BetterPetitPlanet.Integrations.dll",
            "BetterPetitPlanet.AutoInstrument.dll", "BetterPetitPlanet.AutoInstrument.GPUOverlay.dll",
            "coreclr.dll", "createdump.exe", "DirectML.dll", "DirectML.Debug.dll",
            "Melanchall_DryWetMidi_Native32.dll", "Melanchall_DryWetMidi_Native64.dll", "Melanchall_DryWetMidi_Native64.dylib",
            "onnxruntime.lib"
        };

        string[] depsCandidates = IsNestedLayout
            ? [Path.Combine(TargetDirectory, "app", "BetterPetitPlanet.App.deps.json"),
               Path.Combine(TargetDirectory, "app", "BetterPetitPlanet.deps.json")]
            : [Path.Combine(TargetDirectory, "BetterPetitPlanet.App.deps.json"),
               Path.Combine(TargetDirectory, "BetterPetitPlanet.deps.json")];

        string? deps = depsCandidates.FirstOrDefault(File.Exists);
        if (deps is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(deps));
                foreach (var target in document.RootElement.GetProperty("targets").EnumerateObject())
                foreach (var library in target.Value.EnumerateObject())
                foreach (var group in library.Value.EnumerateObject())
                {
                    if (group.Name is not ("runtime" or "native" or "runtimeTargets")) continue;
                    foreach (var item in group.Value.EnumerateObject())
                    {
                        var name = Path.GetFileName(item.Name);
                        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            files.Add(name);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                Trace.TraceWarning("UninstallPlan.DepsReadFailed ErrorType={0}", ex.GetType().Name);
            }
        }

        foreach (var dll in files.Where(name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray())
            files.Add(Path.ChangeExtension(dll, ".pdb"));
        return files;
    }
}
