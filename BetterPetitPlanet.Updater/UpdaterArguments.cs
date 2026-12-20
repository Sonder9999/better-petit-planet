using System.IO;

namespace BetterPetitPlanet.Updater;

public sealed record UpdaterArguments(
    bool IsUpdateMode,
    string TargetDirectory,
    int WaitPid,
    string? ManifestSource,
    bool UseMirror,
    string? CustomMirror,
    bool LaunchAfterComplete,
    bool IsUninstallMode = false)
{
    public static UpdaterArguments Parse(string[] args, string? executablePath = null)
    {
        var isInstall = false;
        var isUpdate = false;
        var isUninstall = false;
        string? target = null;
        var waitPid = 0;
        string? manifest = null;
        var useMirror = true;
        string? customMirror = null;
        var launchAfter = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--install":
                    isInstall = true;
                    break;
                case "--update":
                    isUpdate = true;
                    break;
                case "--uninstall":
                    isUninstall = true;
                    break;
                case "--target":
                    target = i + 1 < args.Length ? args[++i] : string.Empty;
                    break;
                case "--wait-pid" when i + 1 < args.Length:
                case "--pid" when i + 1 < args.Length:
                    int.TryParse(args[++i], out waitPid);
                    break;
                case "--manifest" when i + 1 < args.Length:
                    manifest = args[++i];
                    break;
                case "--mirror" when i + 1 < args.Length:
                    customMirror = args[++i];
                    useMirror = true;
                    break;
                case "--no-mirror":
                    useMirror = false;
                    break;
                case "--launch":
                    launchAfter = true;
                    break;
            }
        }

        // Double-clicking Uninstall.exe with no explicit mode switches opens Uninstall UI directly.
        if (!isInstall && !isUpdate && !isUninstall)
        {
            var exeName = Path.GetFileName(executablePath ?? Environment.ProcessPath ?? string.Empty);
            if (string.Equals(exeName, "Uninstall.exe", StringComparison.OrdinalIgnoreCase))
            {
                isUninstall = true;
            }
        }

        return new UpdaterArguments(
            isUpdate && !isUninstall,
            target ?? (isUninstall ? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) : GetDefaultInstallDirectory()),
            waitPid,
            manifest,
            useMirror,
            customMirror,
            launchAfter && !isUninstall,
            isUninstall);
    }

    public static string GetDefaultInstallDirectory()
    {
        if (Directory.Exists(@"D:\"))
        {
            return @"D:\BetterPetitPlanet";
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BetterPetitPlanet");
    }
}
