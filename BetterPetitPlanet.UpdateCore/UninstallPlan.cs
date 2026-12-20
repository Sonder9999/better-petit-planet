using System.Diagnostics;
using System.Text.Json;

namespace BetterPetitPlanet.UpdateCore;

public sealed class UninstallPlan
{
    private const string MainExe = "BetterPetitPlanet.exe";
    private const string MainDll = "BetterPetitPlanet.dll";
    private const string UninstallExe = "Uninstall.exe";
    private const string LegacyUpdaterExe = "BetterPetitPlanet.Updater.exe";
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

    public UninstallPlan(string targetDirectory, bool removeUserData = false)
    {
        TargetDirectory = ValidateTarget(targetDirectory, out var isNested, out var updaterPath);
        RemoveUserData = removeUserData;
        IsNestedLayout = isNested;
        UpdaterPath = updaterPath;
    }

    public static string ValidateTarget(string path) =>
        ValidateTarget(path, out _, out _);

    private static string ValidateTarget(string path, out bool isNested, out string updaterPath)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("请指定完整的安装目录。");

        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(target)!;
        if (Names.Equals(target, root) || root.StartsWith(@"\\") ||
            target.Split(Path.DirectorySeparatorChar).Any(part => part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidOperationException("不能从根目录、网络路径或设备路径卸载。");

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if ((!string.IsNullOrEmpty(windows) && target.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
            Enum.GetValues<Environment.SpecialFolder>().Any(folder =>
                Names.Equals(target, Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify))) ||
            Names.Equals(target, Directory.GetParent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))?.FullName) ||
            Names.Equals(target, Path.TrimEndingDirectorySeparator(Path.GetTempPath())))
            throw new InvalidOperationException("不能从系统目录或用户主目录卸载。");

        for (var dir = new DirectoryInfo(target); dir is not null; dir = dir.Parent)
        {
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("安装目录不存在或经过目录链接，无法安全卸载。");
        }

        var rootExe = new FileInfo(Path.Combine(target, MainExe));
        if (!rootExe.Exists || rootExe.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"未找到有效的 {MainExe}，请确认这是 BetterPetitPlanet 安装目录。");

        var uninstallFile = new FileInfo(Path.Combine(target, UninstallExe));
        var legacyUpdaterFile = new FileInfo(Path.Combine(target, LegacyUpdaterExe));
        if (uninstallFile.Exists && !uninstallFile.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            updaterPath = uninstallFile.FullName;
        }
        else if (legacyUpdaterFile.Exists && !legacyUpdaterFile.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            updaterPath = legacyUpdaterFile.FullName;
        }
        else
        {
            throw new InvalidOperationException($"未找到有效的 {UninstallExe}，请确认这是 BetterPetitPlanet 安装目录。");
        }

        var nestedAppDir = new DirectoryInfo(Path.Combine(target, "app"));
        var nestedDll = new FileInfo(Path.Combine(target, "app", MainDll));
        var flatDll = new FileInfo(Path.Combine(target, MainDll));

        if (nestedAppDir.Exists && !nestedAppDir.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            nestedDll.Exists && !nestedDll.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            isNested = true;
        }
        else if (flatDll.Exists && !flatDll.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            isNested = false;
        }
        else
        {
            throw new InvalidOperationException($"未找到有效的 {MainDll}，请确认这是 BetterPetitPlanet 安装目录。");
        }

        return target;
    }

    public async Task WaitForExitAsync(int waitPid, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // Unlike the update path, a timeout must abort before deleting anything.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await InstallApplier.WaitForProcessExitAsync(waitPid, Timeout.InfiniteTimeSpan, deadline.Token)
                .ConfigureAwait(false);
            while (IsAppRunning())
                await Task.Delay(300, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("请先退出正在运行的 BetterPetitPlanet，然后重试。");
        }
    }

    private bool IsAppRunning()
    {
        var rootExe = Path.Combine(TargetDirectory, MainExe);
        var nestedExe = Path.Combine(TargetDirectory, "app", MainExe);
        var processes = Process.GetProcessesByName("BetterPetitPlanet");
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        var fileName = process.MainModule?.FileName;
                        if (Names.Equals(fileName, rootExe) || Names.Equals(fileName, nestedExe))
                            return true;
                    }
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    // The caller handles the running updater separately after successful removal.
    public void RemoveFiles(Action? beforeRemovingBinaries = null)
    {
        ValidateTarget(TargetDirectory);
        if (IsAppRunning()) throw new InvalidOperationException("请先退出 BetterPetitPlanet。");

        var root = new DirectoryInfo(TargetDirectory);
        var activeUpdaterName = Path.GetFileName(UpdaterPath);
        var packageFiles = GetPackageFiles();

        foreach (var file in root.GetFiles())
        {
            var name = file.Name;
            if (Names.Equals(name, MainExe) || Names.Equals(name, activeUpdaterName) ||
                (!IsNestedLayout && (Names.Equals(name, MainDll) || Names.Equals(name, "BetterPetitPlanet.deps.json"))))
                continue;

            if (name.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (packageFiles.Contains(name))
                file.Delete();
        }

        foreach (var dir in root.GetDirectories())
        {
            if (Names.Equals(dir.Name, "Assets") || Names.Equals(dir.Name, "runtimes") ||
                (RemoveUserData && (Names.Equals(dir.Name, "config") || Names.Equals(dir.Name, "data"))))
            {
                // DirectoryInfo.Delete does not recurse into Windows junctions or directory symlinks.
                dir.Delete(recursive: true);
            }
            else if (Locales.Contains(dir.Name) && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var resource in dir.GetFiles("*.resources.dll"))
                    resource.Delete();
                if (!dir.EnumerateFileSystemInfos().Any()) dir.Delete();
            }
        }

        // Leave the markers and dependency list in place if shell cleanup fails, so users can retry.
        beforeRemovingBinaries?.Invoke();

        if (IsNestedLayout)
        {
            var appDir = new DirectoryInfo(Path.Combine(TargetDirectory, "app"));
            if (appDir.Exists && !appDir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                appDir.Delete(recursive: true);
            }
        }
        else
        {
            var depsPath = Path.Combine(TargetDirectory, "BetterPetitPlanet.deps.json");
            if (File.Exists(depsPath)) File.Delete(depsPath);
            var dllPath = Path.Combine(TargetDirectory, MainDll);
            if (File.Exists(dllPath)) File.Delete(dllPath);
        }

        File.Delete(Path.Combine(TargetDirectory, MainExe));
    }

    private HashSet<string> GetPackageFiles()
    {
        // Only compare basenames to actual top-level files. Never delete a path supplied by JSON.
        var files = new HashSet<string>(Names)
        {
            MainExe, MainDll, UninstallExe, LegacyUpdaterExe, "BetterPetitPlanet.Updater.dll",
            "BetterPetitPlanet.runtimeconfig.json", "BetterPetitPlanet.deps.json",
            "BetterPetitPlanet.Updater.runtimeconfig.json", "BetterPetitPlanet.Updater.deps.json",
            "BetterPetitPlanet.UpdateCore.dll", "BetterPetitPlanet.GameCapture.dll",
            "BetterPetitPlanet.HotkeyCapture.dll", "BetterPetitPlanet.MusicOverlay.Gpu.dll",
            "BetterPetitPlanet.WindowsInput.dll", "coreclr.dll", "createdump.exe",
            "DirectML.dll", "DirectML.Debug.dll", "Melanchall_DryWetMidi_Native32.dll",
            "Melanchall_DryWetMidi_Native64.dll", "Melanchall_DryWetMidi_Native64.dylib",
            "Microsoft.Web.WebView2.Core.xml", "Microsoft.Web.WebView2.WinForms.xml",
            "Microsoft.Web.WebView2.Wpf.xml", "onnxruntime.lib"
        };

        var deps = IsNestedLayout
            ? Path.Combine(TargetDirectory, "app", "BetterPetitPlanet.deps.json")
            : Path.Combine(TargetDirectory, "BetterPetitPlanet.deps.json");
        if (File.Exists(deps))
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
                Trace.TraceWarning("无法读取依赖清单，仅移除已知文件：{0}", ex.Message);
            }
        }

        foreach (var dll in files.Where(name => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray())
            files.Add(Path.ChangeExtension(dll, ".pdb"));
        return files;
    }
}
