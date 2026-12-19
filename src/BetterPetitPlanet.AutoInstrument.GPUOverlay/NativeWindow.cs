using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

internal static class NativeWindow
{
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint LWA_ALPHA = 0x00000002;

    // Layered + transparent passes input to windows underneath, including those on other threads.
    internal const uint ExtendedStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE |
        WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
    internal const uint Popup = 0x80000000;
    internal const uint NoActivate = 0x0010;
    internal const uint Show = 0x0040;
    internal const uint Quit = 0x0012;
    internal const uint Close = 0x0010;
    internal const uint EraseBackground = 0x0014;
    internal const uint MouseActivate = 0x0021;
    internal const uint HitTest = 0x0084;
    internal const uint DisplayChange = 0x007E;
    internal const uint DPIChange = 0x02E0;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint WindowProc(nint windowHandle, uint message, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WindowClass
    {
        public uint Size, Style;
        public WindowProc Proc;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        public nint HWND;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    internal static uint Wait(nint[] handles, uint timeout)
    {
        uint result = MsgWaitForMultipleObjectsEx((uint)handles.Length, handles, timeout, 0x04FF, 0x0004);
        Check(result != uint.MaxValue);
        return result;
    }

    internal static void Check(bool success)
    {
        if (!success)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    // Initialize the layered HWND before showing it. The composition swap chain supplies per-pixel alpha.
    internal static void InitializeTransparency(nint window) =>
        Check(SetLayeredWindowAttributes(window, 0, byte.MaxValue, LWA_ALPHA));

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern nint GetModuleHandle(string? name);

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern ushort RegisterClassEx(ref WindowClass value);

    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern bool UnregisterClass(string name, nint instance);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern nint CreateWindowEx(uint styleEx, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", ExactSpelling = true)]
    internal static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", ExactSpelling = true)]
    internal static extern bool PeekMessage(out Message message, nint window, uint min, uint max, uint remove);

    [DllImport("user32.dll", ExactSpelling = true)]
    internal static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW", ExactSpelling = true)]
    internal static extern nint DispatchMessage(ref Message message);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint[] handles, uint timeout, uint wakeMask, uint flags);

    [DllImport("user32.dll", EntryPoint = "SetThreadDpiAwarenessContext", ExactSpelling = true)]
    internal static extern nint SetThreadDPIAwarenessContext(nint context);
}
