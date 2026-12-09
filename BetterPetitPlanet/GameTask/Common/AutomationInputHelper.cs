using System;
using System.Runtime.InteropServices;
using System.Threading;
using BetterPetitPlanet.Core.Process;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Foreground-guarded keyboard & mouse input helper shared by StaminaGuard, DialogSkip,
/// ToolWheelSwitcher, BugCatching, and Beachcombing services.
/// </summary>
public static class AutomationInputHelper
{
    public static bool TryKeyDown(GameProcessDetector processDetector, InputOwner owner, string keyName)
    {
        if (!processDetector.IsGameForeground())
            return false;
        ushort sc = HardwareInputSimulator.GetScancode(keyName);
        ushort vk = HardwareInputSimulator.GetVirtualKey(keyName);
        if (sc == 0 && vk == 0)
            return false;
        return HardwareInputSimulator.SendKey(owner, sc, vk, isKeyUp: false);
    }

    public static void KeyUpSafe(InputOwner owner, string keyName)
    {
        ushort sc = HardwareInputSimulator.GetScancode(keyName);
        ushort vk = HardwareInputSimulator.GetVirtualKey(keyName);
        if (sc == 0 && vk == 0)
            return;
        try
        {
            HardwareInputSimulator.SendKey(owner, sc, vk, isKeyUp: true);
        }
        catch
        {
            // best effort
        }
    }

    public static bool TryTapKey(GameProcessDetector processDetector, InputOwner owner, string keyName, int holdMs = 45)
    {
        if (!TryKeyDown(processDetector, owner, keyName))
            return false;
        try
        {
            Thread.Sleep(Math.Clamp(holdMs, 20, 150));
        }
        finally
        {
            KeyUpSafe(owner, keyName);
        }
        return true;
    }

    public static bool TryLeftClick(GameProcessDetector processDetector, int holdMs = 35)
    {
        if (!processDetector.IsGameForeground())
            return false;

        SendMouseFlag(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN);
        try
        {
            Thread.Sleep(Math.Clamp(holdMs, 20, 120));
        }
        finally
        {
            SendMouseFlag(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP);
        }
        return true;
    }

    public static bool TryRightClick(GameProcessDetector processDetector, int holdMs = 35)
    {
        if (!processDetector.IsGameForeground())
            return false;

        SendMouseFlag(User32.MOUSEEVENTF.MOUSEEVENTF_RIGHTDOWN);
        try
        {
            Thread.Sleep(Math.Clamp(holdMs, 20, 120));
        }
        finally
        {
            SendMouseFlag(User32.MOUSEEVENTF.MOUSEEVENTF_RIGHTUP);
        }
        return true;
    }

    private static void SendMouseFlag(User32.MOUSEEVENTF flag)
    {
        var input = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT { dwFlags = flag }
        };
        User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>());
    }
}
