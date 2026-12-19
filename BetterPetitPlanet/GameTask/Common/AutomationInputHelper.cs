using System;
using System.Runtime.InteropServices;
using System.Threading;
using BetterPetitPlanet.Core.Process;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// 自动化任务在游戏窗口失焦时的输入策略。
/// </summary>
public enum WindowFocusLossPolicy
{
    /// <summary>失焦即暂停全部输入（默认安全策略）。</summary>
    PauseOnFocusLoss = 0,

    /// <summary>后台鼠标模式：纯鼠标左键按住/松开或定点点击走 PostMessage，键盘动作仍校验前台。</summary>
    BackgroundMouseOnly = 1
}

/// <summary>
/// 通用自动化后台输入选项（默认关闭后台模式，遵循失焦暂停策略）。
/// </summary>
public sealed class AutomationBackgroundInputOptions
{
    public bool EnableBackgroundMode { get; set; } = false;
    public WindowFocusLossPolicy FocusLossPolicy { get; set; } = WindowFocusLossPolicy.PauseOnFocusLoss;

    public bool CanUseBackgroundMouse =>
        EnableBackgroundMode && FocusLossPolicy == WindowFocusLossPolicy.BackgroundMouseOnly;
}

/// <summary>
/// Foreground-guarded keyboard &amp; mouse input helper with optional PostMessage background mouse channel
/// shared by StaminaGuard, DialogSkip, ToolWheelSwitcher, BugCatching, Beachcombing, and AutoFishing services.
/// </summary>
public static class AutomationInputHelper
{
    public const uint WmMouseMove = 0x0200;
    public const uint WmLButtonDown = 0x0201;
    public const uint WmLButtonUp = 0x0202;
    public static readonly IntPtr MkLButton = (IntPtr)0x0001;

    /// <summary>全局通用自动化后台输入配置（默认关闭）。</summary>
    public static AutomationBackgroundInputOptions BackgroundOptions { get; } = new();

    /// <summary>
    /// 打包客户区坐标为 Win32 LPARAM 格式：(y &lt;&lt; 16) | (x &amp; 0xFFFF)。
    /// </summary>
    public static IntPtr PackClientCoordinates(int clientX, int clientY)
    {
        int packed = unchecked((clientY << 16) | (clientX & 0xFFFF));
        return (IntPtr)packed;
    }

    public static (int X, int Y) UnpackClientCoordinates(IntPtr lParam)
    {
        int raw = unchecked((int)lParam.ToInt64());
        int x = (short)(raw & 0xFFFF);
        int y = (short)((raw >> 16) & 0xFFFF);
        return (x, y);
    }

    public static bool BackgroundMouseDown(IntPtr hwnd, int clientX, int clientY) =>
        BackgroundMouseDown(hwnd, clientX, clientY, PostWindowMessage);

    public static bool BackgroundMouseDown(
        IntPtr hwnd,
        int clientX,
        int clientY,
        Func<IntPtr, uint, IntPtr, IntPtr, bool> postMessage)
    {
        if (hwnd == IntPtr.Zero || postMessage == null)
            return false;

        IntPtr lParam = PackClientCoordinates(clientX, clientY);
        if (!postMessage(hwnd, WmMouseMove, IntPtr.Zero, lParam))
            return false;
        return postMessage(hwnd, WmLButtonDown, MkLButton, lParam);
    }

    public static bool BackgroundMouseUp(IntPtr hwnd, int clientX, int clientY) =>
        BackgroundMouseUp(hwnd, clientX, clientY, PostWindowMessage);

    public static bool BackgroundMouseUp(
        IntPtr hwnd,
        int clientX,
        int clientY,
        Func<IntPtr, uint, IntPtr, IntPtr, bool> postMessage)
    {
        if (hwnd == IntPtr.Zero || postMessage == null)
            return false;

        IntPtr lParam = PackClientCoordinates(clientX, clientY);
        if (!postMessage(hwnd, WmMouseMove, IntPtr.Zero, lParam))
            return false;
        return postMessage(hwnd, WmLButtonUp, IntPtr.Zero, lParam);
    }

    public static bool BackgroundMouseClick(IntPtr hwnd, int clientX, int clientY, int holdMs = 35) =>
        BackgroundMouseClick(hwnd, clientX, clientY, holdMs, PostWindowMessage, Thread.Sleep);

    public static bool BackgroundMouseClick(
        IntPtr hwnd,
        int clientX,
        int clientY,
        int holdMs,
        Func<IntPtr, uint, IntPtr, IntPtr, bool> postMessage,
        Action<int>? sleep = null)
    {
        if (!BackgroundMouseDown(hwnd, clientX, clientY, postMessage))
            return false;

        try
        {
            (sleep ?? Thread.Sleep)(Math.Clamp(holdMs, 10, 150));
        }
        finally
        {
            BackgroundMouseUp(hwnd, clientX, clientY, postMessage);
        }

        return true;
    }

    public static bool TryMouseDown(
        GameProcessDetector processDetector,
        IntPtr hwnd,
        int clientX,
        int clientY,
        AutomationBackgroundInputOptions? options = null)
    {
        var effective = options ?? BackgroundOptions;
        if (effective.CanUseBackgroundMouse && hwnd != IntPtr.Zero)
        {
            return BackgroundMouseDown(hwnd, clientX, clientY);
        }

        if (!processDetector.IsGameForeground())
            return false;

        SendMouseFlag(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN);
        return true;
    }

    public static bool TryMouseUp(
        GameProcessDetector processDetector,
        IntPtr hwnd,
        int clientX,
        int clientY,
        AutomationBackgroundInputOptions? options = null)
    {
        var effective = options ?? BackgroundOptions;
        if (effective.CanUseBackgroundMouse && hwnd != IntPtr.Zero)
        {
            return BackgroundMouseUp(hwnd, clientX, clientY);
        }

        SendMouseFlag(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP);
        return true;
    }

    public static bool TryMouseClick(
        GameProcessDetector processDetector,
        IntPtr hwnd,
        int clientX,
        int clientY,
        int holdMs = 35,
        AutomationBackgroundInputOptions? options = null)
    {
        var effective = options ?? BackgroundOptions;
        if (effective.CanUseBackgroundMouse && hwnd != IntPtr.Zero)
        {
            return BackgroundMouseClick(hwnd, clientX, clientY, holdMs);
        }

        return TryLeftClick(processDetector, holdMs);
    }

    /// <summary>
    /// 键盘与视角通道前台保护：失焦时安全释放已按下按键并返回 false 暂停等待焦点恢复。
    /// </summary>
    public static bool EnsureForegroundOrReleaseKeys(
        GameProcessDetector processDetector,
        InputOwner owner,
        params string[] activeKeys)
    {
        if (processDetector.IsGameForeground())
            return true;

        if (activeKeys != null)
        {
            foreach (var key in activeKeys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    KeyUpSafe(owner, key);
                }
            }
        }

        return false;
    }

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

    private static bool PostWindowMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        return User32.PostMessage(new HWND(hwnd), msg, wParam, lParam);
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

    public static bool TryMoveMouseClient(
        GameProcessDetector processDetector,
        IntPtr hwnd,
        int clientX,
        int clientY)
    {
        if (hwnd == IntPtr.Zero || !processDetector.IsGameForeground())
            return false;

        var pt = new POINT(clientX, clientY);
        if (!User32.ClientToScreen(hwnd, ref pt))
            return false;

        return User32.SetCursorPos(pt.X, pt.Y);
    }

    public static bool TryMoveMouseRelative(
        GameProcessDetector processDetector,
        int dx,
        int dy,
        int steps = 1,
        int stepDelayMs = 8)
    {
        if (!processDetector.IsGameForeground())
            return false;

        int clampedSteps = Math.Clamp(steps, 1, 24);
        int sentX = 0;
        int sentY = 0;
        for (int i = 1; i <= clampedSteps; i++)
        {
            if (!processDetector.IsGameForeground())
                return false;

            int targetX = (int)Math.Round(dx * (i / (double)clampedSteps));
            int targetY = (int)Math.Round(dy * (i / (double)clampedSteps));
            int stepDx = targetX - sentX;
            int stepDy = targetY - sentY;
            sentX = targetX;
            sentY = targetY;

            if (stepDx != 0 || stepDy != 0)
            {
                var input = new User32.INPUT
                {
                    type = User32.INPUTTYPE.INPUT_MOUSE,
                    mi = new User32.MOUSEINPUT
                    {
                        dx = stepDx,
                        dy = stepDy,
                        dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_MOVE
                    }
                };
                User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>());
            }

            if (i < clampedSteps && stepDelayMs > 0)
                Thread.Sleep(stepDelayMs);
        }

        return true;
    }
}
