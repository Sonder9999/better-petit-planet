using System;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using Serilog.Core;
using Serilog.Events;

namespace BetterPetitPlanet.Core.Services;

/// <summary>
/// Central runtime policy for log verbosity and diagnostic/sample artifact retention.
/// Normal users default to Information logs and opt-in diagnostic artifacts; developers can
/// enable full diagnostics via config or environment variables (BPP_DEV_DIAGNOSTICS=1 / BPP_LOG_LEVEL).
/// </summary>
public static class DiagnosticPolicy
{
    public const string EnvDevDiagnostics = "BPP_DEV_DIAGNOSTICS";
    public const string EnvLogLevel = "BPP_LOG_LEVEL";
    public const string EnvFishSampleEnable = "BPP_FISH_SAMPLE_ENABLE";
    public const string EnvFishSampleDisable = "BPP_FISH_SAMPLE_DISABLE";

    private static volatile bool _configDiagnosticsEnabled;

    public static LoggingLevelSwitch LogLevelSwitch { get; } = new(ResolveInitialLogLevel());

    public static bool IsDiagnosticArtifactsEnabled
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable(EnvDevDiagnostics);
            if (IsTruthy(env))
                return true;
            if (IsFalsy(env))
                return false;
            return _configDiagnosticsEnabled;
        }
    }

    public static bool IsFishingSampleCollectionEnabled
    {
        get
        {
            if (IsTruthy(Environment.GetEnvironmentVariable(EnvFishSampleDisable)))
                return false;
            if (IsTruthy(Environment.GetEnvironmentVariable(EnvFishSampleEnable)))
                return true;
            return IsDiagnosticArtifactsEnabled;
        }
    }

    public static void ApplyConfig(GeneralConfig? general)
    {
        _configDiagnosticsEnabled = general?.EnableDiagnosticArtifacts ?? false;

        string? envLevel = Environment.GetEnvironmentVariable(EnvLogLevel);
        if (TryParseLogLevel(envLevel, out var parsedEnv))
        {
            LogLevelSwitch.MinimumLevel = parsedEnv;
            return;
        }

        if (IsTruthy(Environment.GetEnvironmentVariable(EnvDevDiagnostics)))
        {
            LogLevelSwitch.MinimumLevel = LogEventLevel.Debug;
            return;
        }

        if (TryParseLogLevel(general?.LogLevel, out var parsedConfig))
        {
            LogLevelSwitch.MinimumLevel = parsedConfig;
            return;
        }

        LogLevelSwitch.MinimumLevel = _configDiagnosticsEnabled
            ? LogEventLevel.Debug
            : LogEventLevel.Information;
    }

    public static LogEventLevel ResolveInitialLogLevel()
    {
        if (TryParseLogLevel(Environment.GetEnvironmentVariable(EnvLogLevel), out var parsedEnv))
            return parsedEnv;
        if (IsTruthy(Environment.GetEnvironmentVariable(EnvDevDiagnostics)))
            return LogEventLevel.Debug;
        return LogEventLevel.Information;
    }

    public static bool TryParseLogLevel(string? raw, out LogEventLevel level)
    {
        level = LogEventLevel.Information;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        switch (raw.Trim().ToLowerInvariant())
        {
            case "verbose":
            case "trace":
            case "vrb":
                level = LogEventLevel.Verbose;
                return true;
            case "debug":
            case "dbg":
                level = LogEventLevel.Debug;
                return true;
            case "info":
            case "information":
            case "inf":
                level = LogEventLevel.Information;
                return true;
            case "warn":
            case "warning":
            case "wrn":
                level = LogEventLevel.Warning;
                return true;
            case "error":
            case "err":
                level = LogEventLevel.Error;
                return true;
            case "fatal":
            case "critical":
            case "ftl":
                level = LogEventLevel.Fatal;
                return true;
            default:
                return false;
        }
    }

    public static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
            string a = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string b = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Best-effort retention pruning: keeps at most <paramref name="maxKeep"/> newest matching files or directories.
    /// </summary>
    public static void PruneOldEntries(
        string rootDirectory,
        int maxKeep,
        bool directories = true,
        string searchPattern = "*",
        string? protectedPath = null)
    {
        if (maxKeep < 0 || string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            return;

        try
        {
            var entries = directories
                ? Directory.EnumerateDirectories(rootDirectory, searchPattern)
                    .Select(p => new DirectoryInfo(p))
                    .Where(d => !d.Name.StartsWith('.'))
                    .OrderByDescending(d => d.LastWriteTimeUtc)
                    .Cast<FileSystemInfo>()
                    .ToList()
                : Directory.EnumerateFiles(rootDirectory, searchPattern)
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Cast<FileSystemInfo>()
                    .ToList();

            int kept = 0;
            foreach (var entry in entries)
            {
                if (!string.IsNullOrWhiteSpace(protectedPath) && PathsEqual(entry.FullName, protectedPath))
                {
                    kept++;
                    continue;
                }

                if (kept < maxKeep)
                {
                    kept++;
                    continue;
                }

                try
                {
                    if (entry is DirectoryInfo dir)
                        dir.Delete(recursive: true);
                    else
                        entry.Delete();
                }
                catch
                {
                    // Best-effort cleanup only.
                }
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private static bool IsTruthy(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (string.Equals(value.Trim(), "1", StringComparison.Ordinal) ||
         string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(value.Trim(), "on", StringComparison.OrdinalIgnoreCase));

    private static bool IsFalsy(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (string.Equals(value.Trim(), "0", StringComparison.Ordinal) ||
         string.Equals(value.Trim(), "false", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(value.Trim(), "off", StringComparison.OrdinalIgnoreCase));
}
