using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Input;

internal sealed class WindowsInputMonitor : IDisposable
{
    private const uint WmQuit = 0x0012;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int LowLevelKeyboardHook = 13;
    private const int LowLevelMouseHook = 14;
    private readonly Thread _thread;
    private readonly PhysicalInputActivity _activity;
    private readonly Action _onF12;
    private readonly Action _onMonitorFailure;
    private readonly Action<ushort, bool>? _onPhysicalKey;
    private readonly HookCallback _keyboardCallback;
    private readonly HookCallback _mouseCallback;
    private readonly uint _threadId;

    public WindowsInputMonitor(PhysicalInputActivity activity, Action onF12, Action onMonitorFailure,
        Action<ushort, bool>? onPhysicalKey = null)
    {
        _activity = activity;
        _onF12 = onF12;
        _onMonitorFailure = onMonitorFailure;
        _onPhysicalKey = onPhysicalKey;
        _keyboardCallback = OnKeyboardEvent;
        _mouseCallback = OnMouseEvent;
        var started = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() => RunMessageLoop(started)) { IsBackground = true, Name = "Physical input monitor" };
        _thread.Start();
        _threadId = started.Task.GetAwaiter().GetResult();
    }

    private void RunMessageLoop(TaskCompletionSource<uint> started)
    {
        nint keyboard = 0, mouse = 0;
        try
        {
            PeekMessageW(out _, 0, 0, 0, 0); // Create the message queue before publishing the thread ID.
            nint module = GetModuleHandleW(null);
            keyboard = SetWindowsHookExW(LowLevelKeyboardHook, _keyboardCallback, module, 0);
            if (keyboard == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not register the low-level keyboard monitor.");
            }
            mouse = SetWindowsHookExW(LowLevelMouseHook, _mouseCallback, module, 0);
            if (mouse == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not register the low-level mouse monitor.");
            }
            _activity.SetAvailable(true);
            started.SetResult(GetCurrentThreadId());
            int result;
            while ((result = GetMessageW(out var message, 0, 0, 0)) > 0)
            {
                DispatchMessageW(ref message);
            }
            if (result < 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Physical input message loop failed.");
            }
        }
        catch (Exception ex)
        {
            if (!started.TrySetException(ex))
            {
                ReportFailure(ex);
            }
        }
        finally
        {
            _activity.SetAvailable(false);
            if (mouse != 0) UnhookWindowsHookEx(mouse);
            if (keyboard != 0) UnhookWindowsHookEx(keyboard);
        }
    }

    private nint OnKeyboardEvent(int code, nint message, nint data)
    {
        if (code == 0)
        {
            try
            {
                ushort key = (ushort)Marshal.ReadInt32(data);
                uint flags = (uint)Marshal.ReadInt32(data, 8); // KBDLLHOOKSTRUCT.flags
                if (PhysicalInputActivity.IsPhysicalKeyboard(flags))
                {
                    bool down = message == WmKeyDown || message == WmSysKeyDown;
                    if (down && key == WindowsInputTransport.F12)
                        _onF12();
                    _onPhysicalKey?.Invoke(key, down);
                }
                _activity.OnKeyboard((int)message, key, flags);
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        return CallNextHookEx(0, code, message, data);
    }

    private nint OnMouseEvent(int code, nint message, nint data)
    {
        if (code == 0)
        {
            try
            {
                var point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4)); // MSLLHOOKSTRUCT.pt
                _activity.OnMouse((int)message, (uint)Marshal.ReadInt32(data, 8), (uint)Marshal.ReadInt32(data, 12), point);
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    internal static WindowIdentity GetWindowAtPoint(Point point)
    {
        using var dpi = new PerMonitorDPIScope();
        return WindowIdentity.GetRoot(WindowFromPoint(point));
    }

    private void ReportFailure(Exception exception)
    {
        _activity.SetAvailable(false);
        Trace.TraceError("Physical input monitor failed: {0}", exception);
        _onMonitorFailure();
    }

    public void Dispose()
    {
        _activity.SetAvailable(false);
        if (_thread.IsAlive)
        {
            PostThreadMessageW(_threadId, WmQuit, 0, 0);
            if (!_thread.Join(TimeSpan.FromSeconds(1)))
            {
                Trace.TraceError("Physical input monitor did not stop.");
            }
        }
    }

    private delegate nint HookCallback(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? module);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int id, HookCallback callback, nint module, uint threadId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPoint(Point point);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out NativeMessage message, nint window, uint minimum, uint maximum, uint remove);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetMessageW(out NativeMessage message, nint window, uint minimum, uint maximum);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref NativeMessage message);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint threadId, uint message, nuint wParam, nint lParam);
}
