using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.MapScanner;

/// <summary>
/// Live Windows game window adapter backed by GameProcessDetector and screen client-rect capture.
/// </summary>
public sealed class LiveMapWindowAdapter : IMapWindowAdapter
{
    private readonly GameProcessDetector _processDetector;
    private IntPtr _hwnd;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    public LiveMapWindowAdapter(GameProcessDetector processDetector)
    {
        _processDetector = processDetector;
    }

    public bool TryFindWindow(out MapClientRect rect)
    {
        _hwnd = _processDetector.FindMainWindowHandle();
        if (_hwnd == IntPtr.Zero)
        {
            rect = default;
            return false;
        }
        rect = ReadClientRect(_hwnd);
        return rect.Width > 0 && rect.Height > 0;
    }

    public bool EnsureForeground(int timeoutMs)
    {
        if (_hwnd == IntPtr.Zero && !TryFindWindow(out _))
            return false;
        if (_processDetector.IsGameForeground())
        {
            Thread.Sleep(100);
            return true;
        }

        if (!WindowActivator.TryActivate(_hwnd))
            _processDetector.ActivateGameWindow();
        long deadline = Environment.TickCount64 + Math.Max(200, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            if (_processDetector.IsGameForeground())
            {
                Thread.Sleep(150);
                return true;
            }
            Thread.Sleep(50);
        }
        return _processDetector.IsGameForeground();
    }

    public bool IsForeground() => _processDetector.IsGameForeground();

    public MapClientRect GetClientRect()
    {
        if (_hwnd == IntPtr.Zero) _hwnd = _processDetector.FindMainWindowHandle();
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("未检测到《星布谷地》游戏窗口。");
        var rect = ReadClientRect(_hwnd);
        if (rect.Width <= 0 || rect.Height <= 0)
            throw new InvalidOperationException("游戏窗口客户区尺寸无效（窗口可能已最小化）。");
        return rect;
    }

    public Mat CaptureClientFrame()
    {
        _ = GetClientRect();
        long deadline = Environment.TickCount64 + 450;
        while (true)
        {
            var frame = BetterPetitPlanet.GameTask.Common.AutomationFrameHelper.CaptureClientFrame(_hwnd, out _);
            if (frame is not null && !frame.Empty())
                return frame;
            frame?.Dispose();

            if (Environment.TickCount64 >= deadline)
                throw new InvalidOperationException("无法从共享捕获通道获取游戏画面（窗口可能已最小化或未就绪）。");
            Thread.Sleep(15);
        }
    }

    private static MapClientRect ReadClientRect(IntPtr hwnd)
    {
        if (!GetClientRect(hwnd, out var rc)) return default;
        var pt = new NativePoint { X = 0, Y = 0 };
        if (!ClientToScreen(hwnd, ref pt)) return default;
        return new MapClientRect(pt.X, pt.Y, rc.Right - rc.Left, rc.Bottom - rc.Top);
    }
}

/// <summary>
/// Live Windows hardware input adapter routing keys through BetterPetitPlanet's HardwareInputSimulator
/// under a dedicated InputOwner and sending guarded mouse clicks for map UI toggles and zoom.
/// </summary>
public sealed class LiveMapInputAdapter : IMapInputAdapter
{
    private readonly GameProcessDetector _processDetector;
    private readonly ILogger? _logger;
    private readonly InputOwner _owner = new("MapScanner");

    public LiveMapInputAdapter(GameProcessDetector processDetector, ILogger? logger = null)
    {
        _processDetector = processDetector;
        _logger = logger;
    }

    public Task TapKeyAsync(string keyName, int holdMs, CancellationToken cancellationToken) =>
        PressAndHoldAsync(keyName, Math.Clamp(holdMs, 25, 150), cancellationToken);

    public async Task PressAndHoldAsync(string keyName, int holdMs, CancellationToken cancellationToken)
    {
        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return;

        ushort scancode = HardwareInputSimulator.GetScancode(keyName);
        ushort vk = HardwareInputSimulator.GetVirtualKey(keyName);
        if (scancode == 0 && vk == 0) return;

        bool sentDown = HardwareInputSimulator.SendKey(_owner, scancode, vk, isKeyUp: false);
        if (!sentDown)
        {
            _logger?.LogWarning("[MapScanner] SendInput 按下 {Key} 未生效（可能非前台或权限不足）", keyName);
            return;
        }

        try
        {
            await Task.Delay(Math.Clamp(holdMs, 20, 2000), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            HardwareInputSimulator.SendKey(_owner, scancode, vk, isKeyUp: true);
        }
    }

    private const int CursorDriftTolerancePx = 6;

    private static bool IsPhysicalMouseButtonDown() =>
        (User32.GetAsyncKeyState((int)User32.VK.VK_LBUTTON) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState((int)User32.VK.VK_RBUTTON) & 0x8000) != 0;

    private static bool TryGetCursor(out int x, out int y)
    {
        if (User32.GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = y = 0;
        return false;
    }

    private static bool IsNear(int x, int y, int tx, int ty, int tolPx) =>
        Math.Abs(x - tx) <= tolPx && Math.Abs(y - ty) <= tolPx;

    private static bool IsInsideClientRect(MapClientRect rect, int x, int y) =>
        x >= rect.Left && x < rect.Left + rect.Width && y >= rect.Top && y < rect.Top + rect.Height;

    public async Task WaitForMouseSettledAsync(int maxWaitMs, CancellationToken cancellationToken)
    {
        int budgetMs = Math.Clamp(maxWaitMs, 0, 2000);
        if (budgetMs == 0) return;

        long deadline = Environment.TickCount64 + budgetMs;
        TryGetCursor(out int lastX, out int lastY);
        long stableSince = Environment.TickCount64;

        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            bool btnDown = IsPhysicalMouseButtonDown();
            bool moved = TryGetCursor(out int cx, out int cy) && !IsNear(cx, cy, lastX, lastY, 4);
            if (btnDown || moved)
            {
                lastX = cx;
                lastY = cy;
                stableSince = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - stableSince >= 140)
            {
                return;
            }

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(ref NativeClipRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(IntPtr lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeClipRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private static void MoveCursorHardware(int sx, int sy)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int absX = (int)Math.Round(((sx - vx) * 65535.0) / Math.Max(1, vw - 1));
        int absY = (int)Math.Round(((sy - vy) * 65535.0) / Math.Max(1, vh - 1));

        var move = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT
            {
                dx = Math.Clamp(absX, 0, 65535),
                dy = Math.Clamp(absY, 0, 65535),
                dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_MOVE
                        | User32.MOUSEEVENTF.MOUSEEVENTF_ABSOLUTE
                        | User32.MOUSEEVENTF.MOUSEEVENTF_VIRTUALDESK,
                dwExtraInfo = (nint)HardwareInputSimulator.AutomationInputMarker
            }
        };
        User32.SendInput(1, [move], Marshal.SizeOf<User32.INPUT>());
        // Ensure exact physical pixel alignment on mixed-DPI multi-monitor setups.
        User32.SetCursorPos(sx, sy);
    }

    public async Task ClickNormalizedAsync(MapClientRect rect, NormalizedPoint point, int hoverMs, CancellationToken cancellationToken)
    {
        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return;

        // Wait briefly if the user's physical mouse button is still held down (e.g. releasing the Start button).
        long btnDeadline = Environment.TickCount64 + 350;
        while (IsPhysicalMouseButtonDown() && Environment.TickCount64 < btnDeadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }

        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return;

        var (sx, sy) = rect.ToScreenPoint(point);
        int effectiveHoverMs = Math.Clamp(hoverMs, 55, 110);
        var clip = new NativeClipRect { Left = sx - 2, Top = sy - 2, Right = sx + 3, Bottom = sy + 3 };
        bool clipped = false;
        uint sentDown = 0, sentUp = 0;

        try
        {
            // First deliver a real hardware absolute MOVE into the game's UI EventSystem (SetCursorPos alone
            // does not wake Unity's pointer position when transitioning from locked 3D camera to M-map),
            // then confine cursor inside a 5x5 pixel box around the button for the ~120ms hover+click window
            // so user hand drift cannot pull PointerDown/PointerUp onto adjacent controls (e.g. Close 'X').
            MoveCursorHardware(sx, sy);
            clipped = ClipCursor(ref clip);
            // Send a 1px micro-nudge inside the clipped box so the game registers PointerEnter cleanly.
            MoveCursorHardware(sx + 1, sy);
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            MoveCursorHardware(sx, sy);
            await Task.Delay(effectiveHoverMs, cancellationToken).ConfigureAwait(false);

            if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
                return;

            MoveCursorHardware(sx, sy);
            if (TryGetCursor(out int finalX, out int finalY) &&
                (!IsInsideClientRect(rect, finalX, finalY) || !IsNear(finalX, finalY, sx, sy, CursorDriftTolerancePx + 4)))
            {
                _logger?.LogWarning("[MapScanner] 点击前光标偏移过大 ({CurX},{CurY}) vs 目标 ({TarX},{TarY})，跳过误点",
                    finalX, finalY, sx, sy);
                return;
            }

            var down = new User32.INPUT
            {
                type = User32.INPUTTYPE.INPUT_MOUSE,
                mi = new User32.MOUSEINPUT
                {
                    dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN,
                    dwExtraInfo = (nint)HardwareInputSimulator.AutomationInputMarker
                }
            };
            var up = new User32.INPUT
            {
                type = User32.INPUTTYPE.INPUT_MOUSE,
                mi = new User32.MOUSEINPUT
                {
                    dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP,
                    dwExtraInfo = (nint)HardwareInputSimulator.AutomationInputMarker
                }
            };

            sentDown = User32.SendInput(1, [down], Marshal.SizeOf<User32.INPUT>());
            // Always pair a delivered mouse-down with mouse-up at the same target point, even during cancellation.
            await Task.Delay(55).ConfigureAwait(false);
            MoveCursorHardware(sx, sy);
            sentUp = User32.SendInput(1, [up], Marshal.SizeOf<User32.INPUT>());
        }
        finally
        {
            if (clipped)
                ClipCursor(IntPtr.Zero);
        }

        if (sentDown == 0 || sentUp == 0)
            _logger?.LogWarning("[MapScanner] 鼠标点击 ({X},{Y}) 未生效 (down={Down}, up={Up})", sx, sy, sentDown, sentUp);
    }

    public async Task<bool> ScrollWheelNormalizedAsync(MapClientRect rect, NormalizedPoint point, int wheelDelta, CancellationToken cancellationToken)
    {
        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return false;

        var (sx, sy) = rect.ToScreenPoint(point);
        MoveCursorHardware(sx, sy);
        await Task.Delay(25, cancellationToken).ConfigureAwait(false);

        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return false;

        // Re-snap if cursor drifted outside the map client area.
        if (!TryGetCursor(out int cx, out int cy) || !IsInsideClientRect(rect, cx, cy))
            MoveCursorHardware(sx, sy);

        var wheel = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT
            {
                mouseData = wheelDelta,
                dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_WHEEL,
                dwExtraInfo = (nint)HardwareInputSimulator.AutomationInputMarker
            }
        };
        uint sent = User32.SendInput(1, [wheel], Marshal.SizeOf<User32.INPUT>());
        return sent == 1;
    }

    public Task ParkCursorNormalizedAsync(MapClientRect rect, NormalizedPoint point, CancellationToken cancellationToken)
    {
        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;
        var (sx, sy) = rect.ToScreenPoint(point);
        MoveCursorHardware(sx, sy);
        return Task.CompletedTask;
    }

    public void ReleaseAllKeys()
    {
        HardwareInputSimulator.ReleaseOwnedKeys(_owner);
    }
}
