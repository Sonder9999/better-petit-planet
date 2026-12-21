using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using BetterPetitPlanet.GameTask.Music.Service;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Tracks physical player keyboard/mouse activity while filtering out programmatic SendInput events.
/// Used to defer auto-cast while the player is walking or adjusting the camera, and to resume after a settle window.
/// </summary>
public sealed class PlayerInputActivityMonitor : IDisposable
{
    /// <summary>
    /// Signature written into MOUSEINPUT/KEYBDINPUT dwExtraInfo by our own automation layer
    /// so our hook always recognizes self-generated input in addition to LLKHF/LLMHF_INJECTED.
    /// </summary>
    public static readonly UIntPtr ProgramInputSignature = HardwareInputSimulator.AutomationInputMarker;

    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysKeyUp = 0x0105;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmRButtonDown = 0x0204;
    private const uint WmMButtonDown = 0x0207;
    private const uint WmMouseWheel = 0x020A;
    private const uint WmQuit = 0x0012;

    private const uint LlkhfExtended = 0x01;
    private const uint LlkhfInjected = 0x00000010;
    private const uint LlkhfLowerIlInjected = 0x00000002;
    private const uint LlmhfInjected = 0x00000001;
    private const uint LlmhfLowerIlInjected = 0x00000002;

    private const int VkW = 0x57;
    private const int VkA = 0x41;
    private const int VkS = 0x53;
    private const int VkD = 0x44;
    private const int VkSpace = 0x20;
    private const int VkShift = 0x10;
    private const int VkLShift = 0xA0;
    private const int VkRShift = 0xA1;
    private const int VkLeft = 0x25;
    private const int VkUp = 0x26;
    private const int VkRight = 0x27;
    private const int VkDown = 0x28;

    private const int MouseJitterThresholdPx = 8;

    private readonly Thread _hookThread;
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private LowLevelHookProc? _keyboardProc;
    private LowLevelHookProc? _mouseProc;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private uint _hookThreadId;
    private volatile bool _hookInstalled;
    private int _disposed;

    private int _heldMoveMask;
    private int _leftHeld, _rightHeld;
    private static long _nextEpoch;
    private readonly long _epoch = Interlocked.Increment(ref _nextEpoch);
    private readonly PhysicalKeyboardState _keyboard = new();

    internal InputPhysicalObservation ObserveKey(ushort scanCode, ushort vk, bool extended, long epoch)
    {
        if (!IsHookActive || epoch != 0 && epoch != _epoch || scanCode == 0 && vk is 0 or > 255)
            return new(_epoch, false, InputPhysicalState.Unknown);
        var state = _keyboard.GetObservation(scanCode, vk, extended, _epoch) switch
        {
            PhysicalKeyObservation.ObservedHeld => InputPhysicalState.Held,
            PhysicalKeyObservation.ObservedReleased => InputPhysicalState.Released,
            PhysicalKeyObservation.ObservingNoDownSeen => InputPhysicalState.NoDownSeen,
            _ => InputPhysicalState.Unknown
        };
        return new(_epoch, state != InputPhysicalState.Unknown, state);
    }

    internal InputPhysicalObservation ObserveButton(ushort vk, long epoch)
    {
        if (!IsHookActive || epoch != 0 && epoch != _epoch || vk is not (1 or 2))
            return new(_epoch, false, InputPhysicalState.Unknown);
        int held = vk == 1 ? Volatile.Read(ref _leftHeld) : Volatile.Read(ref _rightHeld);
        return new(_epoch, true, held != 0 ? InputPhysicalState.Held : InputPhysicalState.Released);
    }
    private long _lastMoveKeyTickMs;
    private long _lastMouseActivityTickMs;
    private bool _hasLastMousePos;
    private int _lastMouseX;
    private int _lastMouseY;

    public PlayerInputActivityMonitor()
    {
        _keyboard.BeginObservationEpoch(_epoch);
        _hookThread = new Thread(RunHookMessageLoop)
        {
            Name = "BPP-ManualInputMonitor",
            IsBackground = true
        };
        _hookThread.Start();
        _readyEvent.Wait(TimeSpan.FromMilliseconds(500));
    }

    public bool IsHookActive => _hookInstalled && Volatile.Read(ref _disposed) == 0;

    internal long LastMoveKeyTickMs => Interlocked.Read(ref _lastMoveKeyTickMs);
    internal long LastMouseActivityTickMs => Interlocked.Read(ref _lastMouseActivityTickMs);
    internal bool IsMouseButtonHeldNow => Volatile.Read(ref _leftHeld) != 0 || Volatile.Read(ref _rightHeld) != 0;

    internal bool WaitForHooks(CancellationToken ct) =>
        _readyEvent.Wait(TimeSpan.FromSeconds(2), ct) && IsHookActive;

    /// <summary>
    /// Returns true if the player is currently holding any movement key, is still inside the post-movement
    /// settle cooldown, or recently moved/clicked the physical mouse.
    /// </summary>
    public bool IsManualControlBusy(int moveSettleMs = 450, int mouseSettleMs = 300)
    {
        long now = Environment.TickCount64;

        if (!_hookInstalled)
        {
            return IsAnyMoveKeyPressedFallback();
        }

        if (Volatile.Read(ref _heldMoveMask) != 0)
            return true;

        long lastMove = Interlocked.Read(ref _lastMoveKeyTickMs);
        if (lastMove > 0 && (now - lastMove) < moveSettleMs)
            return true;

        long lastMouse = Interlocked.Read(ref _lastMouseActivityTickMs);
        if (lastMouse > 0 && (now - lastMouse) < mouseSettleMs)
            return true;

        return false;
    }

    /// <summary>
    /// Returns true only when the player is actively pressing a movement key right now
    /// (used for immediate interrupt during Aiming without false triggers from slight mouse jitter).
    /// </summary>
    public bool IsMovementKeyHeldNow()
    {
        if (!_hookInstalled)
            return IsAnyMoveKeyPressedFallback();

        return Volatile.Read(ref _heldMoveMask) != 0;
    }

    private void RunHookMessageLoop()
    {
        _hookThreadId = GetCurrentThreadId();
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;

        IntPtr moduleHandle = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, moduleHandle, 0);
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, moduleHandle, 0);
        // Seed pre-existing holds once, before this session can send input. Polling later
        // would confuse our own injected Down with a physical press.
        for (ushort vk = 8; vk < 256; vk++)
        {
            if (vk is 0x10 or 0x11 or 0x12 || (GetAsyncKeyState(vk) & 0x8000) == 0) continue;
            uint scan = MapVirtualKey(vk, 4); // MAPVK_VK_TO_VSC_EX
            _keyboard.Apply((ushort)(scan & 0xff), vk, true, false, (scan >> 8) == 0xe0);
        }
        _leftHeld = GetAsyncKeyState(1) & 0x8000;
        _rightHeld = GetAsyncKeyState(2) & 0x8000;
        _hookInstalled = _keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;
        _readyEvent.Set();

        if (!_hookInstalled)
        {
            CleanupHooks();
            return;
        }

        while (IsHookActive && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        CleanupHooks();
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            RecordKey((uint)wParam.ToInt64(), (ushort)info.ScanCode, (ushort)info.VkCode, info.Flags, info.ExtraInfo);
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    internal void RecordKey(uint message, ushort scanCode, ushort vk, uint flags, UIntPtr extraInfo)
    {
        if (message is not (WmKeyDown or WmSysKeyDown or WmKeyUp or WmSysKeyUp) ||
            (flags & (LlkhfInjected | LlkhfLowerIlInjected)) != 0 ||
            extraInfo == ProgramInputSignature || extraInfo == HardwareInputSimulator.MusicInputMarker) return;
        bool down = message is WmKeyDown or WmSysKeyDown;
        _keyboard.Apply(scanCode, vk, down, false, (flags & LlkhfExtended) != 0);
        int bit = MapMovementKeyBit(vk);
        if (bit == 0) return;
        SetMaskBit(bit, down);
        Interlocked.Exchange(ref _lastMoveKeyTickMs, Environment.TickCount64);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
            bool isInjected = (info.Flags & (LlmhfInjected | LlmhfLowerIlInjected)) != 0
                              || info.ExtraInfo == ProgramInputSignature;
            if (!isInjected)
            {
                uint msg = (uint)wParam.ToInt64();
                if (msg is WmLButtonDown or WmLButtonUp) Volatile.Write(ref _leftHeld, msg == WmLButtonDown ? 1 : 0);
                if (msg is WmRButtonDown or WmRButtonUp) Volatile.Write(ref _rightHeld, msg == WmRButtonDown ? 1 : 0);
                if (msg == WmMouseMove)
                {
                    if (_hasLastMousePos)
                    {
                        int dx = Math.Abs(info.Pt.X - _lastMouseX);
                        int dy = Math.Abs(info.Pt.Y - _lastMouseY);
                        if (dx + dy >= MouseJitterThresholdPx)
                        {
                            Interlocked.Exchange(ref _lastMouseActivityTickMs, Environment.TickCount64);
                            _lastMouseX = info.Pt.X;
                            _lastMouseY = info.Pt.Y;
                        }
                    }
                    else
                    {
                        _hasLastMousePos = true;
                        _lastMouseX = info.Pt.X;
                        _lastMouseY = info.Pt.Y;
                    }
                }
                else if (msg is WmLButtonDown or WmRButtonDown or WmMButtonDown or WmMouseWheel)
                {
                    Interlocked.Exchange(ref _lastMouseActivityTickMs, Environment.TickCount64);
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void SetMaskBit(int bit, bool pressed)
    {
        while (true)
        {
            int cur = Volatile.Read(ref _heldMoveMask);
            int next = pressed ? (cur | bit) : (cur & ~bit);
            if (Interlocked.CompareExchange(ref _heldMoveMask, next, cur) == cur)
                return;
        }
    }

    private static int MapMovementKeyBit(int vk) => vk switch
    {
        VkW => 1 << 0,
        VkA => 1 << 1,
        VkS => 1 << 2,
        VkD => 1 << 3,
        VkSpace => 1 << 4,
        VkShift or VkLShift or VkRShift => 1 << 5,
        VkLeft => 1 << 6,
        VkUp => 1 << 7,
        VkRight => 1 << 8,
        VkDown => 1 << 9,
        _ => 0
    };

    private static bool IsAnyMoveKeyPressedFallback()
    {
        return (GetAsyncKeyState(VkW) & 0x8000) != 0
            || (GetAsyncKeyState(VkA) & 0x8000) != 0
            || (GetAsyncKeyState(VkS) & 0x8000) != 0
            || (GetAsyncKeyState(VkD) & 0x8000) != 0
            || (GetAsyncKeyState(VkSpace) & 0x8000) != 0;
    }

    private void CleanupHooks()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _hookInstalled = false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        if (_hookThread.Join(TimeSpan.FromMilliseconds(400))) _readyEvent.Dispose();
    }

    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public PointStruct Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public PointStruct Pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMsg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMsg lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
