using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BetterPetitPlanet.GameTask.Music.Service;

internal sealed class MusicInputHookNative : IMusicInputHookNative
{
    // A failed unhook may still call managed code. Retired delegates stay rooted, including
    // callbacks which entered before a successful unhook but have not entered managed code yet.
    private static readonly ConcurrentBag<HookProc> CallbackRoots = new();
    public IntPtr Install(MusicKeyboardHookCallback callback)
    {
        HookProc nativeCallback = callback.Invoke;
        CallbackRoots.Add(nativeCallback);
        IntPtr handle = SetWindowsHookEx(13, nativeCallback, GetModuleHandle(null), 0);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }
    public bool Uninstall(IntPtr hook) => UnhookWindowsHookEx(hook);
    public IntPtr CallNext(IntPtr hook, int code, IntPtr message, IntPtr data) => CallNextHookEx(hook, code, message, data);
    public MusicKeyboardHookData ReadKeyboardData(IntPtr data)
    {
        var value = Marshal.PtrToStructure<KeyboardData>(data);
        return new(value.VirtualKey, value.ScanCode, value.Flags, value.ExtraInfo);
    }
    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        public uint VirtualKey, ScanCode, Flags, Time;
        public nuint ExtraInfo;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
