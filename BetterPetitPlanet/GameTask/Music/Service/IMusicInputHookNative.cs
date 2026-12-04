using System;

namespace BetterPetitPlanet.GameTask.Music.Service;

public delegate IntPtr MusicKeyboardHookCallback(int code, IntPtr message, IntPtr data);
public readonly record struct MusicKeyboardHookData(uint VirtualKey, uint ScanCode, uint Flags, nuint ExtraInfo);

/// <summary>All hook boundaries are injectable; constructing an observer does not install a hook.</summary>
public interface IMusicInputHookNative
{
    IntPtr Install(MusicKeyboardHookCallback callback);
    bool Uninstall(IntPtr hook);
    MusicKeyboardHookData ReadKeyboardData(IntPtr data);
    IntPtr CallNext(IntPtr hook, int code, IntPtr message, IntPtr data);
}
