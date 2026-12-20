using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.UpdateCore;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Core.Services;

public sealed class UpdateService
{
    private readonly IConfigService _configService;
    private readonly ILogger<UpdateService> _logger;
    private readonly ManifestClient _manifestClient;

    public string CurrentVersion { get; }
    public UpdateCheckResult? LastCheckResult { get; private set; }

    public UpdateService(IConfigService configService, ILogger<UpdateService> logger)
    {
        _configService = configService;
        _logger = logger;
        _manifestClient = new ManifestClient();
        CurrentVersion = ResolveCurrentVersion();
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var general = _configService.Config.General;
        var result = await _manifestClient.CheckForUpdateAsync(
            CurrentVersion,
            general.CustomManifestUrl,
            general.UseUpdateMirror,
            customMirror: null,
            cancellationToken).ConfigureAwait(false);

        LastCheckResult = result;
        _logger.LogInformation("Update check completed: {Status} - {Message}", result.Status, result.Message);
        return result;
    }

    public bool TryLaunchUpdater(out string? errorMessage)
    {
        errorMessage = null;
        var baseDir = AppPathResolver.InstallRoot;
        var updaterSourceExe = ResolveUpdaterExecutable(baseDir);
        if (updaterSourceExe is null)
        {
            errorMessage = "未在程序目录中找到 Uninstall.exe（更新/卸载程序），请先使用发布脚本构建或重新安装。";
            return false;
        }

        try
        {
            var tempDir = Path.Combine(
                Path.GetTempPath(),
                "BetterPetitPlanetUpdater",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            var sourceDir = Path.GetDirectoryName(updaterSourceExe)!;
            var tempExePath = Path.Combine(tempDir, Path.GetFileName(updaterSourceExe));
            File.Copy(updaterSourceExe, tempExePath, overwrite: true);

            // Copy companion assemblies when running a non-single-file build (e.g. local debug/release).
            foreach (var pattern in new[] { "BetterPetitPlanet.Updater.*", "BetterPetitPlanet.UpdateCore.*", "Wpf.Ui.*" })
            {
                foreach (var file in Directory.EnumerateFiles(sourceDir, pattern))
                {
                    var dest = Path.Combine(tempDir, Path.GetFileName(file));
                    if (!File.Exists(dest))
                    {
                        File.Copy(file, dest, overwrite: true);
                    }
                }
            }

            var general = _configService.Config.General;
            var args = $"--update --target \"{baseDir.TrimEnd('\\')}\" --pid {Environment.ProcessId} --launch";
            if (!general.UseUpdateMirror)
            {
                args += " --no-mirror";
            }

            if (!string.IsNullOrWhiteSpace(general.CustomManifestUrl))
            {
                args += $" --manifest \"{general.CustomManifestUrl.Trim()}\"";
            }

            System.Diagnostics.Process.Start(new ProcessStartInfo
            {
                FileName = tempExePath,
                Arguments = args,
                WorkingDirectory = tempDir,
                UseShellExecute = true
            });

            _logger.LogInformation("Launched updater from {TempExe} with args: {Args}", tempExePath, args);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to launch BetterPetitPlanet.Updater");
            errorMessage = $"启动更新器失败：{ex.Message}";
            return false;
        }
    }

    private static string? ResolveUpdaterExecutable(string baseDir)
    {
        var uninstallAlias = Path.Combine(baseDir, "Uninstall.exe");
        if (File.Exists(uninstallAlias)) return uninstallAlias;

        var primary = Path.Combine(baseDir, "BetterPetitPlanet.Updater.exe");
        if (File.Exists(primary)) return primary;

        var installerAlias = Path.Combine(baseDir, "BetterPetitPlanet-Installer.exe");
        if (File.Exists(installerAlias)) return installerAlias;

        return null;
    }

    private static string ResolveCurrentVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            return plusIdx >= 0 ? infoVer[..plusIdx] : infoVer;
        }

        var ver = assembly.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "0.2.0";
    }
}
