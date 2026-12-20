namespace BetterPetitPlanet.Core;

public static class DisplayPathFormatter
{
    public static string FormatForDisplay(string? path) => FormatForDisplay(
        path,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static string FormatForDisplay(
        string? path,
        string? roamingAppData,
        string? localAppData,
        string? userProfile)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string normalized = path.Trim().Replace('/', '\\');

        if (TryReplacePrefix(normalized, roamingAppData, "%APPDATA%", out string replaced))
            return replaced;

        string? appDataParent = GetParentDirectory(roamingAppData) ?? GetParentDirectory(localAppData);
        if (!string.IsNullOrWhiteSpace(appDataParent))
        {
            string localLow = Path.Combine(appDataParent, "LocalLow");
            if (TryReplacePrefix(normalized, localLow, @"%APPDATA%\..\LocalLow", out replaced))
                return replaced;
        }

        if (TryReplacePrefix(normalized, localAppData, "%LOCALAPPDATA%", out replaced))
            return replaced;

        if (TryReplacePrefix(normalized, userProfile, "%USERPROFILE%", out replaced))
            return replaced;

        return normalized;
    }

    private static string? GetParentDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;
        string trimmed = directory.Trim().Replace('/', '\\').TrimEnd('\\');
        return Path.GetDirectoryName(trimmed);
    }

    private static bool TryReplacePrefix(string path, string? root, string token, out string formatted)
    {
        formatted = path;
        if (string.IsNullOrWhiteSpace(root))
            return false;

        string normalizedRoot = root.Trim().Replace('/', '\\').TrimEnd('\\');
        if (normalizedRoot.Length == 0)
            return false;

        if (string.Equals(path, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            formatted = token;
            return true;
        }

        if (path.StartsWith(normalizedRoot + "\\", StringComparison.OrdinalIgnoreCase))
        {
            formatted = token + path[normalizedRoot.Length..];
            return true;
        }

        return false;
    }
}
