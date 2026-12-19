using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using SystemProcess = System.Diagnostics.Process;

namespace BetterPetitPlanet.Core.Process;

internal readonly record struct WindowIdentity(nint Handle, uint ProcessId)
{
    public static WindowIdentity GetForegroundRoot() => GetRoot(GetForegroundWindow());

    public static WindowIdentity GetRoot(nint window)
    {
        if (window == 0)
        {
            return default;
        }

        const uint RootAncestor = 2; // Parent chain only. Owned top-level windows have their own root.
        nint root = GetAncestor(window, RootAncestor);
        nint target = root == 0 ? window : root;
        return new WindowIdentity(target, GetProcessId(target));
    }

    public static uint GetProcessId(nint window)
    {
        GetWindowThreadProcessId(window, out uint processId);
        return processId;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint window, uint flags);
}

internal sealed class WindowsGameWindowSource : IGameWindowSource
{
    public IEnumerable<GameWindowCandidate> GetVisibleWindows()
    {
        var processes = new Dictionary<uint, string>();
        var candidates = new List<GameWindowCandidate>();
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window))
            {
                return true;
            }
            uint pid = WindowIdentity.GetProcessId(window);
            if (pid == 0)
            {
                return true;
            }
            if (!processes.TryGetValue(pid, out string? process))
            {
                processes[pid] = process = GetProcessName(pid);
            }
            candidates.Add(new GameWindowCandidate(new WindowIdentity(window, pid), process, GetTitle(window)));
            return true;
        }, 0);
        return candidates;
    }

    public bool IsCurrent(WindowIdentity window) =>
        IsWindowVisible(window.Handle) && WindowIdentity.GetProcessId(window.Handle) == window.ProcessId;

    public bool TryGetGeometry(nint window, out WindowGeometry geometry) => WindowGeometry.TryRead(window, out geometry);

    public WindowIdentity GetForegroundRoot() => WindowIdentity.GetForegroundRoot();

    private static string GetProcessName(uint processId)
    {
        try
        {
            using var process = SystemProcess.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // The process can exit or become inaccessible during enumeration.
            return string.Empty;
        }
    }

    private static string GetTitle(nint window)
    {
        int length = GetWindowTextLengthW(window);
        if (length <= 0)
        {
            return string.Empty;
        }
        var title = new StringBuilder(length + 1);
        GetWindowTextW(window, title, title.Capacity);
        return title.ToString();
    }

    private delegate bool EnumWindowsCallback(nint window, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint window);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, StringBuilder text, int maxCount);
}
