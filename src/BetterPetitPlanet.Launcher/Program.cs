using System.Diagnostics;
using System.Runtime.InteropServices;

var rootDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
var appExe = Path.Combine(rootDir, "app", "BetterPetitPlanet.App.exe");
if (!File.Exists(appExe))
{
    var fallbackExe = Path.Combine(rootDir, "app", "BetterPetitPlanet.exe");
    if (File.Exists(fallbackExe))
        appExe = fallbackExe;
}

if (!File.Exists(appExe))
{
    MessageBoxW(
        IntPtr.Zero,
        $"Main executable not found:\n{appExe}\n\nPlease reinstall BetterPetitPlanet.",
        "BetterPetitPlanet",
        0x00000010u);
    return 1;
}

try
{
    var psi = new ProcessStartInfo
    {
        FileName = appExe,
        WorkingDirectory = rootDir,
        UseShellExecute = false
    };
    psi.Environment["BPP_INSTALL_ROOT"] = rootDir;
    foreach (var arg in args)
        psi.ArgumentList.Add(arg);

    Process.Start(psi);
    return 0;
}
catch (Exception ex)
{
    MessageBoxW(
        IntPtr.Zero,
        $"Failed to start BetterPetitPlanet:\n{ex.Message}",
        "BetterPetitPlanet",
        0x00000010u);
    return 1;
}

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
