using System.Diagnostics;
using System.Runtime.InteropServices;

var rootDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
var appExe = Path.Combine(rootDir, "app", "BetterPetitPlanet.exe");

if (!File.Exists(appExe))
{
    MessageBoxW(
        IntPtr.Zero,
        $"未找到主程序文件：\n{appExe}\n\n请重新安装 BetterPetitPlanet。",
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
    {
        psi.ArgumentList.Add(arg);
    }

    Process.Start(psi);
    return 0;
}
catch (Exception ex)
{
    MessageBoxW(
        IntPtr.Zero,
        $"启动 BetterPetitPlanet 失败：\n{ex.Message}",
        "BetterPetitPlanet",
        0x00000010u);
    return 1;
}

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
