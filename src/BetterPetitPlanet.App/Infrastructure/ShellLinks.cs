using System.Diagnostics;

namespace BetterPetitPlanet.App.Infrastructure;

internal static class ShellLinks
{
    public static void OpenURL(string? URL)
    {
        if (Uri.TryCreate(URL, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
            uri.UserInfo.Length == 0)
            Open(uri.AbsoluteUri);
    }

    public static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Open(folder);
    }

    private static void Open(string target)
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }
}
