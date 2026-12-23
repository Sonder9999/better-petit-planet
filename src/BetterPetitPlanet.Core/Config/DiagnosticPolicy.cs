namespace BetterPetitPlanet.Core.Config;

public enum AppLogLevel { Verbose, Debug, Information, Warning, Error, Fatal }

public static class DiagnosticPolicy
{
    public static AppLogLevel Parse(string? value) => TryParse(value) ?? AppLogLevel.Information;

    public static AppLogLevel MinimumLevel(GeneralConfig settings) =>
        TryParse(Environment.GetEnvironmentVariable("BPP_LOG_LEVEL")) ??
        (DeveloperMode() == true ? AppLogLevel.Debug : Parse(settings.LogLevel));

    public static bool ArtifactsEnabled(GeneralConfig settings) => DeveloperMode() ?? settings.EnableDiagnosticArtifacts;

    private static bool? DeveloperMode() => Environment.GetEnvironmentVariable("BPP_DEV_DIAGNOSTICS")?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "on" => true,
        "0" or "false" or "off" => false,
        _ => null
    };

    private static AppLogLevel? TryParse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "verbose" or "trace" or "vrb" => AppLogLevel.Verbose,
        "debug" or "dbg" => AppLogLevel.Debug,
        "information" or "info" or "inf" => AppLogLevel.Information,
        "warning" or "warn" or "wrn" => AppLogLevel.Warning,
        "error" or "err" => AppLogLevel.Error,
        "fatal" or "critical" or "ftl" => AppLogLevel.Fatal,
        _ => null
    };
}
