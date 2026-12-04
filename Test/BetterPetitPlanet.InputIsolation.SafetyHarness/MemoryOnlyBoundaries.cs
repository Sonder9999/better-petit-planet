// Compile-time replacements for external types, NOT wrappers around installed libraries.
// Every method below is managed code and mutates only this process's memory.
namespace Microsoft.Extensions.Logging
{
    public interface ILogger { }
    public interface ILogger<T> : ILogger { }
    public static class LoggerExtensions
    {
        public static void LogInformation(this ILogger logger, string message, params object?[] args) { }
        public static void LogWarning(this ILogger logger, string message, params object?[] args) { }
        public static void LogWarning(this ILogger logger, Exception error, string message, params object?[] args) { }
        public static void LogError(this ILogger logger, Exception error, string message, params object?[] args) { }
        public static void LogError(this ILogger logger, EventId id, Exception error, string message, params object?[] args) { }
        public static void LogError(this ILogger logger, EventId id, string message, params object?[] args) { }
        public static void LogError(this ILogger logger, string message, params object?[] args) { }
        public static void LogDebug(this ILogger logger, Exception error, string message, params object?[] args) { }
        public static void LogDebug(this ILogger logger, string message, params object?[] args) { }
    }
    public readonly record struct EventId(int Id);
}

namespace Vanara.PInvoke
{
    public readonly record struct HWND(IntPtr Value)
    {
        public static explicit operator IntPtr(HWND value) => value.Value;
        public static implicit operator HWND(IntPtr value) => new(value);
    }
    public struct POINT(int x, int y) { public int X = x; public int Y = y; }
    public readonly record struct RECT(int Width, int Height);

    public static class User32
    {
        public enum MAPVK { MAPVK_VK_TO_VSC, MAPVK_VSC_TO_VK }
        public enum INPUTTYPE { INPUT_KEYBOARD = 1 }
        [Flags] public enum KEYEVENTF { KEYEVENTF_EXTENDEDKEY = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_SCANCODE = 8 }
        public enum WindowMessage { WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202 }
        public enum GetAncestorFlag { GA_ROOT }
        public enum VK : ushort
        {
            VK_TAB = 9, VK_RETURN = 13, VK_SHIFT = 16, VK_CONTROL = 17, VK_MENU = 18,
            VK_ESCAPE = 27, VK_SPACE = 32,
            VK_A = 65, VK_B = 66, VK_D = 68, VK_F = 70, VK_J = 74, VK_K = 75, VK_L = 76, VK_S = 83,
            VK_LWIN = 91, VK_RWIN = 92,
            VK_LSHIFT = 160, VK_RSHIFT = 161, VK_LCONTROL = 162, VK_RCONTROL = 163,
            VK_LMENU = 164, VK_RMENU = 165
        }

        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public KEYEVENTF dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        public struct INPUT { public INPUTTYPE type; public KEYBDINPUT ki; }
        public sealed record KeyEvent(ushort Scan, ushort Vk, bool IsUp, IntPtr Target, bool Extended = false);
        public static List<KeyEvent> Events { get; } = [];
        // SendInput SCANCODE ignores VK. Window messages instead address their VK
        // in their original window. Metadata must not become a second key identity.
        private static readonly HashSet<(ushort Code, bool Extended, IntPtr Target, bool ScanCode)> Held = [];
        public static uint? NextSubmittedCount { get; set; }
        public static bool ThrowNextSend { get; set; }
        public static bool RejectAllSends { get; set; }
        public static bool FailNextPost { get; set; }
        public static Action? BeforeSend { get; set; }
        public static int SendCalls { get; private set; }
        public static int PostCalls { get; private set; }

        public static void Reset()
        {
            Events.Clear(); Held.Clear(); NextSubmittedCount = null;
            ThrowNextSend = false; RejectAllSends = false; FailNextPost = false; SendCalls = 0; PostCalls = 0; BeforeSend = null;
        }
        public static bool IsDown(ushort scan, ushort vk, IntPtr target = default, bool extended = false) =>
            Held.Contains(target == IntPtr.Zero ? (scan, extended, target, true) : (vk, extended, target, false));
        public static bool IsMouseDown(IntPtr target) => Held.Contains(((ushort)0xfffe, false, target, false));
        public static HWND GetForegroundWindow() => new(new IntPtr(42));
        public static HWND GetAncestor(HWND window, GetAncestorFlag flag) => window;

        public static uint SendInput(uint count, INPUT[] inputs, int size)
        {
            SendCalls++;
            BeforeSend?.Invoke();
            if (ThrowNextSend)
            {
                ThrowNextSend = false;
                throw new InvalidOperationException("Configured memory-only native failure");
            }
            uint sent = RejectAllSends ? 0 : Math.Min(NextSubmittedCount ?? count, count);
            NextSubmittedCount = null;
            foreach (var input in inputs.Take((int)sent))
            {
                bool scanCode = (input.ki.dwFlags & KEYEVENTF.KEYEVENTF_SCANCODE) != 0;
                bool extended = (input.ki.dwFlags & KEYEVENTF.KEYEVENTF_EXTENDEDKEY) != 0;
                var key = (scanCode ? input.ki.wScan : input.ki.wVk, extended, IntPtr.Zero, scanCode);
                bool up = (input.ki.dwFlags & KEYEVENTF.KEYEVENTF_KEYUP) != 0;
                Events.Add(new(input.ki.wScan, input.ki.wVk, up, IntPtr.Zero, extended));
                if (up) Held.Remove(key); else Held.Add(key);
            }
            return sent;
        }

        public static bool PostMessage(HWND window, WindowMessage message, IntPtr vk, IntPtr parameter)
        {
            PostCalls++;
            if (FailNextPost) { FailNextPost = false; return false; }
            ushort scan = (ushort)((parameter.ToInt64() >> 16) & 0xff);
            bool mouse = message is WindowMessage.WM_LBUTTONDOWN or WindowMessage.WM_LBUTTONUP;
            bool up = message is WindowMessage.WM_KEYUP or WindowMessage.WM_LBUTTONUP;
            bool extended = (parameter.ToInt64() & (1 << 24)) != 0;
            var key = (mouse ? (ushort)0xfffe : (ushort)vk.ToInt64(), extended, (IntPtr)window, false);
            Events.Add(new(scan, (ushort)vk.ToInt64(), up, (IntPtr)window, extended));
            if (up) Held.Remove(key); else Held.Add(key);
            return true;
        }
        public static bool PostMessage(IntPtr window, uint message, IntPtr vk, IntPtr parameter) =>
            PostMessage(new HWND(window), (WindowMessage)message, vk, parameter);
        public static bool GetClientRect(IntPtr window, out RECT rect) { rect = new(2560, 1440); return true; }
        public static bool GetCursorPos(out POINT point) { point = new(0, 0); return true; }
        public static bool ClientToScreen(IntPtr window, ref POINT point) => true;
        public static bool SetCursorPos(int x, int y) => true;
        public static bool IsWindow(IntPtr window) => window != IntPtr.Zero;
        public static bool IsIconic(IntPtr window) => false;

        public static short GetAsyncKeyState(ushort vk) => 0;
        public static short GetKeyState(ushort vk) => 0;
        public static uint MapVirtualKey(uint key, MAPVK mode) => (key, mode) switch
        {
            (0x41, MAPVK.MAPVK_VK_TO_VSC) => 0x1e,
            (0x46, MAPVK.MAPVK_VK_TO_VSC) => 0x21,
            (0x42, MAPVK.MAPVK_VK_TO_VSC) => 0x30,
            (0x53, MAPVK.MAPVK_VK_TO_VSC) => 0x1f,
            (0x44, MAPVK.MAPVK_VK_TO_VSC) => 0x20,
            (0x4a, MAPVK.MAPVK_VK_TO_VSC) => 0x24,
            (0x4b, MAPVK.MAPVK_VK_TO_VSC) => 0x25,
            (0x4c, MAPVK.MAPVK_VK_TO_VSC) => 0x26,
            (0x10, MAPVK.MAPVK_VK_TO_VSC) => 0x2a,
            (0x11, MAPVK.MAPVK_VK_TO_VSC) => 0x1d,
            (0x12, MAPVK.MAPVK_VK_TO_VSC) => 0x38,
            (0x1e, MAPVK.MAPVK_VSC_TO_VK) => 0x41,
            (0x21, MAPVK.MAPVK_VSC_TO_VK) => 0x46,
            (0x30, MAPVK.MAPVK_VSC_TO_VK) => 0x42,
            (0x1f, MAPVK.MAPVK_VSC_TO_VK) => 0x53,
            (0x20, MAPVK.MAPVK_VSC_TO_VK) => 0x44,
            (0x24, MAPVK.MAPVK_VSC_TO_VK) => 0x4a,
            (0x25, MAPVK.MAPVK_VSC_TO_VK) => 0x4b,
            (0x26, MAPVK.MAPVK_VSC_TO_VK) => 0x4c,
            (0x2a, MAPVK.MAPVK_VSC_TO_VK) => 0x10,
            (0x1d, MAPVK.MAPVK_VSC_TO_VK) => 0x11,
            (0x38, MAPVK.MAPVK_VSC_TO_VK) => 0x12,
            _ => throw new InvalidOperationException($"Unconfigured memory-only key mapping: {key}/{mode}")
        };
    }
}
