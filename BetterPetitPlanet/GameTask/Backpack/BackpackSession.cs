using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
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

internal interface IBackpackLifecycle
{
    void EndSession();
}

public sealed class BackpackSession(GameProcessDetector detector) : IBackpackSession, IBackpackLifecycle, IDisposable
{
    private const int ActionSettleMs = 220;
    private const int OpenKeySettleMs = 750;
    private const int MaxTransitionAttempts = 6;
    private const int RequiredStableWorldFrames = 2;
    private const int RequiredStableInventoryFrames = 2;

    private readonly InputOwner _owner = new("Backpack");
    private IntPtr _window;
    private PlayerInputActivityMonitor? _activityMonitor;
    private Func<ushort, ushort, bool, long, InputPhysicalObservation>? _previousObservationProvider;
    private bool _installedObservationProvider;
    private long _inputBaselineMs;
    private int _ownedButtons;
    private int _inFlight;

    public int OpenKeySentCount { get; private set; }
    public int RecoveryActionCount { get; private set; }
    public int OwnedButtonsCount => Volatile.Read(ref _ownedButtons);
    public int InFlightCount => Volatile.Read(ref _inFlight);
    public BackpackSceneState InitialSceneState { get; private set; } = BackpackSceneState.Unknown;

    private void Guard(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed() || HardwareInputSimulator.IsClosing)
            throw new OperationCanceledException("Backpack scan stopped.", token);
        if (_window == IntPtr.Zero || User32.GetForegroundWindow() != _window || !detector.IsGameForegroundCached())
            throw new InvalidOperationException("Game lost foreground during backpack scan.");
        if (_activityMonitor is { IsHookActive: true } monitor)
        {
            if (monitor.IsMovementKeyHeldNow() || monitor.IsMouseButtonHeldNow ||
                monitor.LastMoveKeyTickMs > _inputBaselineMs || monitor.LastMouseActivityTickMs > _inputBaselineMs)
                throw new OperationCanceledException("BackpackManualInput", token);
        }
    }

    public async Task WaitAsync(int milliseconds, CancellationToken token)
    {
        long start = Environment.TickCount64;
        int remaining = milliseconds;
        while (remaining > 0)
        {
            await Task.Delay(Math.Min(remaining, 25), token).ConfigureAwait(false);
            Guard(token);
            remaining = milliseconds - (int)(Environment.TickCount64 - start);
        }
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
        OpenKeySentCount = 0;
        RecoveryActionCount = 0;
        InitialSceneState = BackpackSceneState.Unknown;

        _window = detector.FindMainWindowHandle();
        if (_window == IntPtr.Zero)
            throw new InvalidOperationException("未检测到运行中的《星布谷地》游戏窗口，请先启动游戏。");

        // Auto-activate the game window when the user starts the scan from BetterPetitPlanet's UI.
        if (User32.GetForegroundWindow() != _window)
        {
            if (User32.IsIconic(_window))
                User32.ShowWindow(_window, ShowWindowCommand.SW_RESTORE);
            User32.SetForegroundWindow(_window);
            long focusStart = Environment.TickCount64;
            while (User32.GetForegroundWindow() != _window)
            {
                token.ThrowIfCancellationRequested();
                if (AutomationFrameHelper.IsF12Pressed() || HardwareInputSimulator.IsClosing)
                    throw new OperationCanceledException("Backpack scan stopped.", token);
                if (Environment.TickCount64 - focusStart > 2500)
                    throw new TimeoutException("未能激活《星布谷地》游戏窗口，请先切换到游戏画面。");
                await Task.Delay(80, token).ConfigureAwait(false);
            }
            await Task.Delay(120, token).ConfigureAwait(false);
        }

        // Start manual activity monitoring after focus settles so the UI click that launched the scan is ignored.
        UninstallObservationProvider();
        _activityMonitor?.Dispose();
        _activityMonitor = new PlayerInputActivityMonitor();
        _activityMonitor.WaitForHooks(token);
        if (_activityMonitor.IsHookActive &&
            HardwareInputSimulator.ObservationProvider is null &&
            HardwareInputSimulator.PhysicalKeyGuard is null)
        {
            _previousObservationProvider = HardwareInputSimulator.ObservationProvider;
            HardwareInputSimulator.ObservationProvider = _activityMonitor.ObserveKey;
            _installedObservationProvider = true;
        }
        _inputBaselineMs = Environment.TickCount64;
        Guard(token);

        long deadline = Environment.TickCount64 + 8000;
        int attempts = 0;
        int mapDismissAttempts = 0;
        int stableWorldFrames = 0;
        int stableInventoryFrames = 0;
        long lastActionMs = 0;
        bool openAttempted = false;
        bool firstFrame = true;

        while (Environment.TickCount64 < deadline)
        {
            Guard(token);
            using var frame = Capture(token);
            var observation = BackpackSceneDetector.Detect(frame);
            if (firstFrame)
            {
                InitialSceneState = observation.State;
                firstFrame = false;
            }

            if (observation.State == BackpackSceneState.Inventory)
            {
                stableWorldFrames = 0;
                // Already in inventory on entry: return immediately without ever sending E / OpenKey.
                if (!openAttempted || ++stableInventoryFrames >= RequiredStableInventoryFrames)
                    return;
                await WaitAsync(35, token).ConfigureAwait(false);
                continue;
            }

            stableInventoryFrames = 0;
            int settleWindowMs = openAttempted ? OpenKeySettleMs : ActionSettleMs;
            bool settling = lastActionMs > 0 && Environment.TickCount64 - lastActionMs < settleWindowMs;

            if (observation.State == BackpackSceneState.WorldPlayable && observation.HasTopHud)
            {
                if (++stableWorldFrames < RequiredStableWorldFrames || settling)
                {
                    await WaitAsync(40, token).ConfigureAwait(false);
                    continue;
                }
                if (attempts >= MaxTransitionAttempts)
                    throw new InvalidOperationException("已到达大世界但打开背包失败次数过多，已安全停止输入。");

                await TapKeyAsync(key, token).ConfigureAwait(false);
                OpenKeySentCount++;
                openAttempted = true;
                attempts++;
                lastActionMs = Environment.TickCount64;
                stableWorldFrames = 0;
                await WaitAsync(80, token).ConfigureAwait(false);
                continue;
            }

            stableWorldFrames = 0;
            if (settling)
            {
                await WaitAsync(40, token).ConfigureAwait(false);
                continue;
            }

            switch (observation.State)
            {
                case BackpackSceneState.WorldMap:
                    if (attempts >= MaxTransitionAttempts)
                        throw new InvalidOperationException("退出大地图失败次数过多，已安全停止输入。");
                    await TapKeyAsync(mapDismissAttempts++ == 0 ? "M" : "Escape", token).ConfigureAwait(false);
                    RecoveryActionCount++;
                    attempts++;
                    lastActionMs = Environment.TickCount64;
                    break;
                case BackpackSceneState.MenuOrConfig:
                case BackpackSceneState.ToolWheelOpen:
                    if (attempts >= MaxTransitionAttempts)
                        throw new InvalidOperationException("退出菜单失败次数过多，已安全停止输入。");
                    await TapKeyAsync("Escape", token).ConfigureAwait(false);
                    RecoveryActionCount++;
                    attempts++;
                    lastActionMs = Environment.TickCount64;
                    break;
                case BackpackSceneState.DialogueOrNewSpecies:
                    if (attempts >= MaxTransitionAttempts)
                        throw new InvalidOperationException("跳过对话失败次数过多，已安全停止输入。");
                    await ClickRawAsync(new Point2d(0.5, 0.72), token).ConfigureAwait(false);
                    RecoveryActionCount++;
                    attempts++;
                    lastActionMs = Environment.TickCount64;
                    break;
                default:
                    // Unknown or transitioning screen: wait without sending blind keys.
                    await WaitAsync(60, token).ConfigureAwait(false);
                    break;
            }
        }

        throw new TimeoutException("未能在超时时间内确认背包界面，已安全停止输入。");
    }

    private async Task VerifyInventoryAsync(CancellationToken token)
    {
        long start = Environment.TickCount64;
        while (Environment.TickCount64 - start < 1000)
        {
            Guard(token);
            using var frame = Capture(token);
            if (BackpackSceneDetector.Detect(frame).State == BackpackSceneState.Inventory)
                return;
            await WaitAsync(20, token).ConfigureAwait(false);
        }
        throw new InvalidOperationException("无法确认当前仍在背包界面，已安全停止输入。");
    }

    private async Task TapKeyAsync(string key, CancellationToken token)
    {
        Guard(token);
        ushort scan = HardwareInputSimulator.GetScancode(key);
        ushort vk = HardwareInputSimulator.GetVirtualKey(key);
        Interlocked.Increment(ref _inFlight);
        try
        {
            if (!HardwareInputSimulator.SendKey(_owner, scan, vk, false))
                throw new IOException($"Key rejected: {key}");
            await WaitAsync(45, token).ConfigureAwait(false);
        }
        finally
        {
            try { HardwareInputSimulator.ReleaseOwnedKeys(_owner); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }
    }

    private static void Mouse(User32.MOUSEEVENTF flags, int dx = 0, int dy = 0, int delta = 0)
    {
        var input = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                dwFlags = flags,
                mouseData = delta,
                dwExtraInfo = (IntPtr)HardwareInputSimulator.AutomationInputMarker
            }
        };
        if (User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>()) != 1)
            throw new IOException($"Mouse input rejected: {flags}");
    }

    private void Move(Point2d point, CancellationToken token)
    {
        Guard(token);
        var rect = AutomationFrameHelper.ReadClientRect(_window);
        if (rect.Width <= 0 || rect.Height <= 0)
            throw new InvalidOperationException("Invalid game client rect.");
        int sx = rect.Left + (int)Math.Round(Math.Clamp(point.X, 0.0, 1.0) * (rect.Width - 1));
        int sy = rect.Top + (int)Math.Round(Math.Clamp(point.Y, 0.0, 1.0) * (rect.Height - 1));
        int vx = User32.GetSystemMetrics(User32.SystemMetric.SM_XVIRTUALSCREEN);
        int vy = User32.GetSystemMetrics(User32.SystemMetric.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, User32.GetSystemMetrics(User32.SystemMetric.SM_CXVIRTUALSCREEN) - 1);
        int vh = Math.Max(1, User32.GetSystemMetrics(User32.SystemMetric.SM_CYVIRTUALSCREEN) - 1);
        int absX = Math.Clamp((int)Math.Round((sx - vx) * 65535.0 / vw), 0, 65535);
        int absY = Math.Clamp((int)Math.Round((sy - vy) * 65535.0 / vh), 0, 65535);
        Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_MOVE | User32.MOUSEEVENTF.MOUSEEVENTF_ABSOLUTE | User32.MOUSEEVENTF.MOUSEEVENTF_VIRTUALDESK, absX, absY);
    }

    private async Task ClickRawAsync(Point2d point, CancellationToken token)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            Move(point, token);
            await WaitAsync(65, token).ConfigureAwait(false);
            Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN);
            Interlocked.Increment(ref _ownedButtons);
            try { await WaitAsync(65, token).ConfigureAwait(false); }
            finally
            {
                try { Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP); }
                finally { Interlocked.Decrement(ref _ownedButtons); }
            }
            await WaitAsync(40, token).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public async Task ClickAsync(Point2d point, CancellationToken token)
    {
        await VerifyInventoryAsync(token).ConfigureAwait(false);
        await ClickRawAsync(point, token).ConfigureAwait(false);
        Move(new(.934, .785), token);
    }

    public async Task ScrollAsync(int ticks, CancellationToken token)
    {
        await VerifyInventoryAsync(token).ConfigureAwait(false);
        Interlocked.Increment(ref _inFlight);
        try
        {
            Move(new(.80, .5), token);
            await WaitAsync(30, token).ConfigureAwait(false);
            Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_WHEEL, delta: ticks * 120);
            Move(new(.934, .785), token);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private void UninstallObservationProvider()
    {
        if (!_installedObservationProvider) return;
        _installedObservationProvider = false;
        if (_activityMonitor is { } monitor &&
            ReferenceEquals(HardwareInputSimulator.ObservationProvider?.Target, monitor))
        {
            HardwareInputSimulator.ObservationProvider = _previousObservationProvider;
        }
        _previousObservationProvider = null;
    }

    public void EndSession()
    {
        try { HardwareInputSimulator.ReleaseOwnedKeys(_owner); }
        catch { /* best effort cleanup */ }
        if (Interlocked.Exchange(ref _ownedButtons, 0) > 0)
        {
            try { Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP); }
            catch { /* best effort cleanup */ }
        }
        UninstallObservationProvider();
        _activityMonitor?.Dispose();
        _activityMonitor = null;
    }

    public void Dispose() => EndSession();
}
