namespace BetterPetitPlanet.Core;

internal static class UpdateFilePaths
{
    internal const string PendingJournal = "transaction/pending.json";
    internal const string PendingUpdaterDirectory = "Updater.new";

    private static readonly string[] ReservedNames = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"];
    private static readonly char[] InvalidCharacters = ['<', '>', ':', '"', '|', '?', '*'];

    public static string NormalizeRelative(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024)
            throw new InvalidDataException("Update.UnsafeZIPPath");

        string normalized = value.Replace('\\', '/');
        string[] segments = normalized.Split('/');
        if (segments.Length > 48 || segments.Any(InvalidSegment))
            throw new InvalidDataException("Update.UnsafeZIPPath");
        return normalized;
    }

    private static bool InvalidSegment(string segment)
    {
        if (segment.Length is 0 or > 255 || segment.EndsWith(' ') || segment.EndsWith('.') ||
            segment.IndexOfAny(InvalidCharacters) >= 0 || segment.Any(char.IsControl))
            return true;
        string baseName = segment.Split('.', 2)[0].TrimEnd(' ');
        return ReservedNames.Contains(baseName, StringComparer.OrdinalIgnoreCase) ||
            (baseName.Length == 4 && "123456789¹²³".Contains(baseName[3]) &&
                (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                 baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    public static bool Under(string path, string directory) =>
        path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);

    public static bool IsProtected(string relative) =>
        Under(relative, "config") || Under(relative, PendingUpdaterDirectory) ||
        Under(relative, "data/cache") || Under(relative, "data/state") ||
        relative.EndsWith("_cookies.json", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals("data/wiki_unlocks.json", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals("data/wiki_display_settings.json", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals("data/market_best_cache.json", StringComparison.OrdinalIgnoreCase);

    public static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public static void EnsureNoReparsePoints(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if (GetAttributes(current) is { } attributes && attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Update.UnsafeZIPPath");
    }
}
