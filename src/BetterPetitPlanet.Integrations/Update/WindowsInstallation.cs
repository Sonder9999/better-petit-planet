using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace BetterPetitPlanet.Integrations.Update;

[SupportedOSPlatform("windows")]
public sealed class WindowsInstallation(
    string registryPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\BetterPetitPlanet")
{
    public void Register(string directory, string version, bool updateOnly = false)
    {
        try
        {
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (updateOnly && !IsRegisteredHere(target)) return;

            var exe = ResolveRootExecutable(target);
            var uninstallExe = Path.Combine(target, UninstallPlan.UninstallExe);
            var updater = File.Exists(uninstallExe)
                ? uninstallExe
                : Path.Combine(target, UninstallPlan.LegacyUpdaterExe);
            if (exe is null || !File.Exists(updater)) return;

            using var key = Registry.CurrentUser.CreateSubKey(registryPath);
            key.SetValue("DisplayName", "BetterPetitPlanet");
            key.SetValue("DisplayVersion", version.TrimStart('v', 'V'));
            key.SetValue("Publisher", "BetterPetitPlanet");
            key.SetValue("InstallLocation", target);
            key.SetValue("DisplayIcon", exe);
            key.SetValue("UninstallString", $"\"{updater}\" --uninstall --target \"{target}\"");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("WindowsInstallation.RegisterFailed ErrorType={0}", ex.GetType().Name);
        }
    }

    private bool IsRegisteredHere(string target)
    {
        using var key = Registry.CurrentUser.OpenSubKey(registryPath);
        return key?.GetValue("InstallLocation") is string location &&
               Path.TrimEndingDirectorySeparator(location).Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    public void Unregister(string target)
    {
        if (IsRegisteredHere(Path.TrimEndingDirectorySeparator(target)))
            Registry.CurrentUser.DeleteSubKey(registryPath, throwOnMissingSubKey: false);
    }

    public static void CreateShortcut(string target, Environment.SpecialFolder folder)
    {
        try
        {
            UpdateShortcut(target, Environment.GetFolderPath(folder), remove: false);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("WindowsInstallation.CreateShortcutFailed Folder={0} ErrorType={1}", folder, ex.GetType().Name);
        }
    }

    public void Uninstall(UninstallPlan plan)
    {
        plan.RemoveFiles(() =>
        {
            UpdateShortcut(plan.TargetDirectory, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), remove: true);
            UpdateShortcut(plan.TargetDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Programs), remove: true);
            ScheduleCleanup(plan);
            Unregister(plan.TargetDirectory);
        });
    }

    private static string? ResolveRootExecutable(string target)
    {
        string launcher = Path.Combine(target, UninstallPlan.RootLauncherExe);
        if (File.Exists(launcher)) return launcher;
        string appExe = Path.Combine(target, UninstallPlan.MainAppExe);
        return File.Exists(appExe) ? appExe : null;
    }

    private static void UpdateShortcut(string target, string directory, bool remove)
    {
        if (string.IsNullOrEmpty(directory)) return;
        var path = Path.Combine(directory, "BetterPetitPlanet.lnk");
        var exe = ResolveRootExecutable(target) ?? Path.Combine(target, UninstallPlan.RootLauncherExe);
        var altExe = Path.Combine(target, UninstallPlan.MainAppExe);
        if (remove ? !File.Exists(path) : !File.Exists(exe)) return;

        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try
            {
                if (remove)
                {
                    string targetPath = (string)link.TargetPath;
                    if (string.Equals(targetPath, exe, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(targetPath, altExe, StringComparison.OrdinalIgnoreCase))
                        File.Delete(path);
                }
                else
                {
                    link.TargetPath = exe;
                    link.WorkingDirectory = target;
                    link.Description = "BetterPetitPlanet";
                    link.Save();
                }
            }
            finally
            {
                Marshal.ReleaseComObject((object)link);
            }
        }
        finally
        {
            Marshal.ReleaseComObject((object)shell);
        }
    }

    private static void ScheduleCleanup(UninstallPlan plan)
    {
        var updater = new FileInfo(plan.UpdaterPath);
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command",
                """
                $ErrorActionPreference = 'Stop'
                try {
                    $parent = Get-Process -Id $env:BPP_PID -ErrorAction SilentlyContinue
                    if ($parent) { $parent.WaitForExit() }
                    $file = [IO.FileInfo]::new($env:BPP_UPDATER)
                    $dir = $file.Directory
                    for ($attempt = 0; $attempt -lt 5; $attempt++) {
                        Start-Sleep -Milliseconds 500
                        for ($p = $dir; $p; $p = $p.Parent) {
                            if ($p.Attributes -band [IO.FileAttributes]::ReparsePoint) { exit }
                        }
                        $file.Refresh()
                        if ($file.LastWriteTimeUtc.Ticks -ne [long]$env:BPP_STAMP -or
                            [IO.File]::Exists([IO.Path]::Combine($dir.FullName, 'BetterPetitPlanet.exe')) -or
                            [IO.File]::Exists([IO.Path]::Combine($dir.FullName, 'BetterPetitPlanet.App.exe'))) { exit }
                        try {
                            $file.Delete()
                            if (!$dir.GetFileSystemInfos().Length) { $dir.Delete() }
                            exit
                        } catch [IO.IOException] { if ($attempt -eq 4) { throw } }
                    }
                } catch {
                    $_ | Out-File -LiteralPath ($env:BPP_UPDATER + '.log') -NoClobber
                }
                """
            }
        };
        start.Environment["BPP_PID"] = Environment.ProcessId.ToString();
        start.Environment["BPP_UPDATER"] = updater.FullName;
        start.Environment["BPP_STAMP"] = updater.LastWriteTimeUtc.Ticks.ToString();
        using var cleanup = Process.Start(start) ?? throw new IOException("Updater.Uninstall.CleanupLaunchFailed");
    }
}
