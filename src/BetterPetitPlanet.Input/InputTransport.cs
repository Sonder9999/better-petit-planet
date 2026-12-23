using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Input;

internal enum InputButtonKind { Keyboard, LeftMouse, RightMouse }

internal readonly record struct InputButton(InputButtonKind Kind, ushort ScanCode = 0, bool Extended = false);
internal readonly record struct InputTransition(InputButton Button, bool IsDown);

internal interface IInputTransport
{
    InputButton? MapKey(nint window, ushort virtualKey);
    int Send(ReadOnlySpan<InputTransition> transitions);
    bool ScrollWheel(int detents) => false;
    bool MoveCursor(Point screenPoint);
    bool MoveCursorRelative(int dx, int dy);
    bool PostLeftButton(nint window, int clientX, int clientY, bool isDown) => false;
    bool GetCursorPosition(out Point screenPoint)
    {
        screenPoint = default;
        return false;
    }
    bool SetCursorClip(Rectangle? screenRect) => true;
}

internal sealed class WindowsInputTransport : IInputTransport
{
    internal const ushort F12 = BetterPetitPlanet.Core.Config.HotkeyConfig.EmergencyStopKey;
    private const uint ScanCodeFlag = 0x0008;
    private const uint ExtendedKeyFlag = 0x0001;
    private const uint KeyUpFlag = 0x0002;
    private const uint MouseMoveFlag = 0x0001;
    private const uint VirtualDesktopFlag = 0x4000;
    private const uint AbsoluteFlag = 0x8000;

    public InputButton? MapKey(nint window, ushort virtualKey)
    {
        uint thread = GetWindowThreadProcessId(window, out _);
        if (thread == 0)
        {
            return null;
        }

        const uint VirtualKeyToExtendedScanCode = 4;
        uint scanCode = MapVirtualKeyExW(virtualKey, VirtualKeyToExtendedScanCode, GetKeyboardLayout(thread));
        uint prefix = scanCode >> 8;
        return scanCode != 0 && prefix is 0 or 0xE0
            ? new InputButton(InputButtonKind.Keyboard, (ushort)(scanCode & 0xff), prefix == 0xE0)
            : null;
    }

    public int Send(ReadOnlySpan<InputTransition> transitions)
    {
        Span<NativeInput> inputs = stackalloc NativeInput[transitions.Length];
        for (int i = 0; i < inputs.Length; i++)
        {
            var (button, isDown) = transitions[i];
            inputs[i] = button.Kind switch
            {
                InputButtonKind.Keyboard => new NativeInput
                {
                    Type = 1,
                    Data = new InputData
                    {
                        Keyboard = new KeyboardData
                        {
                            ScanCode = button.ScanCode,
                            Flags = ScanCodeFlag | (button.Extended ? ExtendedKeyFlag : 0) | (isDown ? 0 : KeyUpFlag)
                        }
                    }
                },
                InputButtonKind.LeftMouse => MouseInput(isDown ? 0x0002u : 0x0004u),
                InputButtonKind.RightMouse => MouseInput(isDown ? 0x0008u : 0x0010u),
                _ => throw new ArgumentOutOfRangeException(nameof(transitions))
            };
        }

        return SendNative(inputs);
    }

    public bool ScrollWheel(int detents)
    {
        const uint wheel = 0x0800;
        var input = MouseInput(wheel);
        input.Data.Mouse.ButtonData = unchecked((uint)(detents * 120));
        return SendNative([input]) == 1;
    }

    public bool MoveCursor(Point screenPoint)
    {
        using var dpi = new PerMonitorDPIScope();
        var desktop = new Rectangle(GetSystemMetrics(76), GetSystemMetrics(77),
            GetSystemMetrics(78), GetSystemMetrics(79)); // SM_X/Y/CX/CYVIRTUALSCREEN
        if (!desktop.Contains(screenPoint) || MonitorFromPoint(screenPoint, 0) == 0)
        {
            return false;
        }

        var input = MouseInput(MouseMoveFlag | VirtualDesktopFlag | AbsoluteFlag);
        // Target the center of each pixel in the 65536-unit SendInput coordinate space.
        input.Data.Mouse.X = ToAbsolute(screenPoint.X - desktop.X, desktop.Width);
        input.Data.Mouse.Y = ToAbsolute(screenPoint.Y - desktop.Y, desktop.Height);
        if (SendNative([input]) != 1)
            return false;
        // Align exact physical pixel on mixed-DPI multi-monitor layouts after hardware move.
        SetCursorPos(screenPoint.X, screenPoint.Y);
        return true;
    }

    public bool GetCursorPosition(out Point screenPoint)
    {
        using var dpi = new PerMonitorDPIScope();
        return GetCursorPos(out screenPoint);
    }

    public bool SetCursorClip(Rectangle? screenRect)
    {
        using var dpi = new PerMonitorDPIScope();
        if (screenRect is not { } rect)
            return ClipCursor(0);
        var native = new NativeRect { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };
        return ClipCursor(ref native);
    }

    public bool MoveCursorRelative(int dx, int dy)
    {
        var input = MouseInput(MouseMoveFlag);
        input.Data.Mouse.X = dx;
        input.Data.Mouse.Y = dy;
        return SendNative([input]) == 1;
    }

    public bool PostLeftButton(nint window, int clientX, int clientY, bool isDown)
    {
        if (window == 0)
            return false;

        const uint WmLButtonDown = 0x0201;
        const uint WmLButtonUp = 0x0202;
        nuint wParam = isDown ? 1u : 0u;
        nint lParam = ((clientY & 0xFFFF) << 16) | (clientX & 0xFFFF);
        bool ok = PostMessageW(window, isDown ? WmLButtonDown : WmLButtonUp, wParam, lParam);
        if (!ok)
        {
            Trace.TraceWarning("PostMessageW left button {0} failed (Win32 error {1}).",
                isDown ? "down" : "up", Marshal.GetLastPInvokeError());
        }
        return ok;
    }

    private static int ToAbsolute(int offset, int length) =>
        (int)(((2L * offset + 1) * 65_536) / (2L * length));

    private static NativeInput MouseInput(uint flags) => new()
    {
        Data = new InputData { Mouse = new MouseData { Flags = flags } }
    };

    private static unsafe int SendNative(ReadOnlySpan<NativeInput> inputs)
    {
        fixed (NativeInput* pointer = inputs)
        {
            int sent = (int)SendInput((uint)inputs.Length, pointer, sizeof(NativeInput));
            if (sent != inputs.Length)
            {
                Trace.TraceWarning("SendInput accepted {0} of {1} events (Win32 error {2}).",
                    sent, inputs.Length, Marshal.GetLastPInvokeError());
            }
            return sent;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardData Keyboard;
        [FieldOffset(0)] public MouseData Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        public int X;
        public int Y;
        public uint ButtonData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern unsafe uint SendInput(uint count, NativeInput* inputs, int inputSize);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyExW(uint code, uint mapType, nint layout);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int metric);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(ref NativeRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(nint rect);
}
