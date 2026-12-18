using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

/// <summary>
/// Non-exclusive WH_KEYBOARD_LL hook on a dedicated background STA message-pump thread
/// listening for physical F12 presses (avoiding Win32 RegisterHotKey 1409) to trigger EmergencyStop.
/// </summary>
public sealed class GlobalF12Hook : IDisposable
{
    private const int WhKeyboardLl = 13, WmKeyDown = 0x0100, WmSysKeyDown = 0x0104;
    private const uint WmQuit = 0x0012, PmNoRemove = 0x0000;
    internal const uint VkF12 = 0x7B, LlkhfInjected = 0x00000010;
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct { public uint VkCode, ScanCode, Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int PtX, PtY; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern int GetMessageW(out NativeMsg lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out NativeMsg lpMsg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMsg lpMsg);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref NativeMsg lpMsg);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private readonly EmergencyStop _emergencyStop;
    private readonly object _gate = new();
    private LowLevelKeyboardProc? _proc;
    private Thread? _pumpThread;
    private IntPtr _hookHandle;
    private uint _threadId;
    private volatile bool _isRegistered;
    private int _disposed;

    public bool IsRegistered => _isRegistered;
    public int LastWin32Error { get; private set; }

    public GlobalF12Hook(EmergencyStop emergencyStop) =>
        _emergencyStop = emergencyStop ?? throw new ArgumentNullException(nameof(emergencyStop));

    public static bool ShouldTrigger(int wParam, uint vkCode, uint flags) =>
        (wParam == WmKeyDown || wParam == WmSysKeyDown) && vkCode == VkF12 && (flags & LlkhfInjected) == 0;

    public bool Start(TimeSpan? startupTimeout = null)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (_isRegistered && _pumpThread is { IsAlive: true }) return true;

            using var ready = new ManualResetEventSlim(false);
            bool started = false;
            _proc = HookCallback;
            var thread = new Thread(() =>
            {
                _threadId = GetCurrentThreadId();
                PeekMessageW(out _, IntPtr.Zero, 0, 0, PmNoRemove);
                IntPtr hook = SetWindowsHookExW(WhKeyboardLl, _proc, GetModuleHandleW(null), 0);
                if (hook == IntPtr.Zero)
                {
                    LastWin32Error = Marshal.GetLastWin32Error();
                    _isRegistered = false;
                    _emergencyStop.SetRegistered(false);
                    ready.Set();
                    return;
                }
                _hookHandle = hook;
                _isRegistered = true;
                started = true;
                _emergencyStop.SetRegistered(true);
                ready.Set();
                try
                {
                    while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        TranslateMessage(ref msg);
                        DispatchMessageW(ref msg);
                    }
                }
                finally
                {
                    if (_hookHandle != IntPtr.Zero) { UnhookWindowsHookEx(_hookHandle); _hookHandle = IntPtr.Zero; }
                    _isRegistered = false;
                    _emergencyStop.SetRegistered(false);
                }
            }) { IsBackground = true, Name = "NavV2-GlobalF12Hook" };
            thread.SetApartmentState(ApartmentState.STA);
            _pumpThread = thread;
            thread.Start();
            ready.Wait(startupTimeout ?? TimeSpan.FromSeconds(3));
            return started && _isRegistered;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero)
        {
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            if (ShouldTrigger(unchecked((int)wParam.ToInt64()), info.VkCode, info.Flags))
                try { _emergencyStop.Signal(); } catch { }
        }
        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Thread? thread;
        uint tid;
        lock (_gate) { thread = _pumpThread; tid = _threadId; _pumpThread = null; _threadId = 0; }
        if (tid != 0) PostThreadMessageW(tid, WmQuit, IntPtr.Zero, IntPtr.Zero);
        if (thread is { IsAlive: true } && Thread.CurrentThread != thread)
            thread.Join(TimeSpan.FromMilliseconds(1500));
        _isRegistered = false;
        _emergencyStop.SetRegistered(false);
    }
}
