using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Backpack;

public interface IBackpackSession
{
    Mat Capture(CancellationToken token);
    Task OpenAsync(string key, CancellationToken token);
    Task ClickAsync(Point2d point, CancellationToken token);
    Task ScrollAsync(int ticks, CancellationToken token);
    Task WaitAsync(int milliseconds, CancellationToken token) => Task.Delay(milliseconds, token);
}

public sealed class BackpackSession(GameProcessDetector detector) : IBackpackSession
{
    private IntPtr _window;

    private void Guard(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed() || HardwareInputSimulator.IsClosing)
            throw new OperationCanceledException("Backpack scan stopped.", token);
        if (_window == IntPtr.Zero || User32.GetForegroundWindow() != _window || !detector.IsGameForegroundCached())
            throw new InvalidOperationException("Game lost foreground during backpack scan.");
    }

    public Mat Capture(CancellationToken token)
    {
        for (int attempt = 0; attempt < 12; attempt++)
        {
            Guard(token);
            bool allowFallback = attempt >= 8;
            var frame = AutomationFrameHelper.CaptureClientFrame(_window, out _, allowFallback);
            if (frame is not null)
                return frame;
            Thread.Sleep(80);
        }
        throw new IOException("Cannot capture game client.");
    }

    public async Task OpenAsync(string key, CancellationToken token)
    {
        _window = detector.FindMainWindowHandle();
        if (_window == IntPtr.Zero)
            throw new InvalidOperationException("未检测到运行中的《星布谷地》游戏窗口，请先启动游戏。");

        // Auto-activate the game window when the user starts the scan from BetterPetitPlanet's UI.
        if (User32.GetForegroundWindow() != _window)
        {
            if (User32.IsIconic(_window))
            {
                User32.ShowWindow(_window, ShowWindowCommand.SW_RESTORE);
            }
            User32.SetForegroundWindow(_window);
            for (int i = 0; i < 25; i++)
            {
                token.ThrowIfCancellationRequested();
                if (AutomationFrameHelper.IsF12Pressed() || HardwareInputSimulator.IsClosing)
                    throw new OperationCanceledException("Backpack scan stopped.", token);
                if (User32.GetForegroundWindow() == _window)
                    break;
                await Task.Delay(100, token).ConfigureAwait(false);
            }
            await Task.Delay(120, token).ConfigureAwait(false);
        }

        Guard(token);
        var owner = new InputOwner("Backpack");
        ushort scan = HardwareInputSimulator.GetScancode(key), vk = HardwareInputSimulator.GetVirtualKey(key);
        try
        {
            if (!HardwareInputSimulator.SendKey(owner, scan, vk, false)) throw new IOException("Backpack key rejected.");
            await Task.Delay(45, token).ConfigureAwait(false);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(owner);
        }
    }

    private static void Mouse(User32.MOUSEEVENTF flags, int delta = 0)
    {
        var input = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT { dwFlags = flags, mouseData = delta }
        };
        if (User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>()) != 1)
            throw new IOException($"Mouse input rejected: {flags}");
    }

    private void Move(Point2d point, CancellationToken token)
    {
        Guard(token);
        AutomationFrameHelper.SetCursorNormalized(AutomationFrameHelper.ReadClientRect(_window), point.X, point.Y);
        Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_MOVE);
    }

    public async Task ClickAsync(Point2d point, CancellationToken token)
    {
        Move(point, token);
        await Task.Delay(65, token).ConfigureAwait(false);
        Guard(token);
        Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN);
        try { await Task.Delay(65, token).ConfigureAwait(false); }
        finally { Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP); }
        await Task.Delay(40, token).ConfigureAwait(false);
        Move(new(.934, .785), token);
    }

    public async Task ScrollAsync(int ticks, CancellationToken token)
    {
        Move(new(.80, .5), token);
        await Task.Delay(30, token).ConfigureAwait(false);
        Guard(token);
        Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_WHEEL, ticks * 120);
        Move(new(.934, .785), token);
    }
}
