using System.Globalization;
using System.IO;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Updater;

public sealed record UpdaterArguments(
    bool IsUpdateMode, bool IsUninstallMode, string TargetDirectory, int WaitPID, string? ManifestSource,
    bool? UseMirrors, string? CustomMirror, bool LaunchAfterComplete, bool HotDataOnly, string? Channel)
{
    public static UpdaterArguments Parse(string[] args, AppPathResolver? paths = null, string? processName = null)
    {
        paths ??= new();
        string target = paths.BaseDirectory;
        int PID = 0;
        string? manifest = null, mirror = null, channel = null;
        bool updating = false, uninstalling = false, hotData = false;
        bool? mirrors = null, launch = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--update": updating = true; break;
                case "--uninstall": uninstalling = true; break;
                case "--hot-data": hotData = true; break;
                case "--target": target = new AppPathResolver(paths.ResolveConfiguredPath(ReadValue(ref i))).BaseDirectory; break;
                case "--manifest": manifest = ReadValue(ref i); break;
                case "--mirror": mirror = ReadValue(ref i); mirrors = true; break;
                case "--no-mirror": mirrors = false; break;
                case "--launch": launch = true; break;
                case "--no-launch": launch = false; break;
                case "--pid":
                    if (!int.TryParse(ReadValue(ref i), NumberStyles.None, CultureInfo.InvariantCulture, out PID) || PID <= 0)
                        throw new ArgumentException("Updater.InvalidArguments");
                    break;
                case "--channel":
                    channel = ReadValue(ref i).ToLowerInvariant();
                    if (channel is not ("stable" or "beta"))
                        throw new ArgumentException("Updater.InvalidArguments");
                    break;
                default: throw new ArgumentException("Updater.InvalidArguments");
            }
        }

        if (!updating && !hotData && !uninstalling)
        {
            string exeName = processName ?? Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
            if (string.Equals(exeName, "Uninstall", StringComparison.OrdinalIgnoreCase))
                uninstalling = true;
        }

        if (uninstalling && (updating || hotData))
            throw new ArgumentException("Updater.InvalidArguments");

        return new(updating, uninstalling, target, PID, manifest, mirrors, mirror,
            launch ?? (updating && !hotData), hotData, channel);

        string ReadValue(ref int index)
        {
            if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]) || args[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Updater.InvalidArguments");
            return args[index];
        }
    }
}
