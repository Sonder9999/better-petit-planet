using System.Drawing;
using System.Runtime.InteropServices;

namespace BetterPetitPlanet.Core.Process;

internal readonly record struct WindowGeometry(Rectangle ClientScreenRect, double DPIScale, bool IsMinimized)
{
    public static bool TryRead(nint window, out WindowGeometry geometry)
    {
        using var dpiContext = new PerMonitorDPIScope();
        double dpiScale = GetDPIForWindow(window) / 96.0;
        if (dpiScale == 0)
        {
            geometry = default;
            return false;
        }

        if (IsIconic(window))
        {
            geometry = new WindowGeometry(Rectangle.Empty, dpiScale, true);
            return true;
        }

        if (!GetClientRect(window, out var bounds))
        {
            geometry = default;
            return false;
        }

        var topLeft = new Point(bounds.Left, bounds.Top);
        var bottomRight = new Point(bounds.Right, bounds.Bottom);
        if (!ClientToScreen(window, ref topLeft) || !ClientToScreen(window, ref bottomRight))
        {
            geometry = default;
            return false;
        }

        geometry = new WindowGeometry(
            Rectangle.FromLTRB(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y), dpiScale, false);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref Point point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow", ExactSpelling = true)]
    private static extern uint GetDPIForWindow(nint window);
}

internal readonly ref struct PerMonitorDPIScope
{
    private readonly nint _previousContext;

    public PerMonitorDPIScope() => _previousContext = SetThreadDPIAwarenessContext(-4); // Per-monitor v2.

    public void Dispose()
    {
        if (_previousContext != 0)
        {
            SetThreadDPIAwarenessContext(_previousContext);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SetThreadDpiAwarenessContext", ExactSpelling = true)]
    private static extern nint SetThreadDPIAwarenessContext(nint context);
}
