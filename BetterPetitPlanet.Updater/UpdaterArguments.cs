using System.IO;

namespace BetterPetitPlanet.Updater;

public sealed record UpdaterArguments(
    bool IsUpdateMode,
    string TargetDirectory,
    int WaitPid,
    string? ManifestSource,
    bool UseMirror,
    string? CustomMirror,
    bool LaunchAfterComplete)
{
    public static UpdaterArguments Parse(string[] args)
    {
        var isUpdate = false;
        var target = GetDefaultInstallDirectory();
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
                case "--update":
                    isUpdate = true;
                    break;
                case "--target" when i + 1 < args.Length:
                    target = args[++i];
                    break;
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

        return new UpdaterArguments(
            isUpdate,
            target,
            waitPid,
            manifest,
            useMirror,
            customMirror,
            launchAfter);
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
