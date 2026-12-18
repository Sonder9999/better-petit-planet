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

    public async Task ClickNormalizedAsync(MapClientRect rect, NormalizedPoint point, int hoverMs, CancellationToken cancellationToken)
    {
        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return;

        var (sx, sy) = rect.ToScreenPoint(point);
        User32.SetCursorPos(sx, sy);
        if (hoverMs > 0)
            await Task.Delay(Math.Clamp(hoverMs, 10, 500), cancellationToken).ConfigureAwait(false);

        if (!_processDetector.IsGameForeground() || cancellationToken.IsCancellationRequested)
            return;

        var down = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT { dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN }
        };
        var up = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT { dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP }
        };

        uint sentDown = User32.SendInput(1, [down], Marshal.SizeOf<User32.INPUT>());
        // Always pair a delivered mouse-down with mouse-up, even during cancellation.
        await Task.Delay(30).ConfigureAwait(false);
        uint sentUp = User32.SendInput(1, [up], Marshal.SizeOf<User32.INPUT>());
        if (sentDown == 0 || sentUp == 0)
            _logger?.LogWarning("[MapScanner] 鼠标点击 ({X},{Y}) 未生效 (down={Down}, up={Up})", sx, sy, sentDown, sentUp);
    }

    public void ReleaseAllKeys()
    {
        HardwareInputSimulator.ReleaseOwnedKeys(_owner);
    }
}
