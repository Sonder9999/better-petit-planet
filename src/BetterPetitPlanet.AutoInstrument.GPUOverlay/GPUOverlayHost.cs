using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

internal sealed class GPUOverlayHost : IDisposable
{
    private const uint FrameLatencyWaitMs = 100;
    private const int DeviceRecoveryLimit = 3;
    private static readonly TimeSpan DeviceHealthCheckInterval = TimeSpan.FromMilliseconds(3 * FrameLatencyWaitMs);

    private readonly object _signalGate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly IGPUOverlayContent _content;
    private readonly TimeProvider _clock;
    private readonly Func<nint, int, int, float, IGPUOverlayDevice> _createDevice;
    private readonly TimeSpan _shutdownTimeout;
    private readonly NativeWindow.WindowProc _windowProc;
    private readonly FrameStatistics _statistics = new();
    private WindowState _desired = new(Rectangle.Empty, 96, false);
    private WindowState? _applied;
    private volatile bool _stopping;
    private bool _closing;
    private int _dirty = 1;
    private bool _recreate;
    private Exception? _failure;

    public GPUOverlayHost(IGPUOverlayContent content, TimeProvider clock)
        : this(content, clock, static (window, width, height, dpi) => new CompositionDevice(window, width, height, dpi),
            TimeSpan.FromSeconds(5))
    {
    }

    internal GPUOverlayHost(IGPUOverlayContent content, TimeProvider clock,
        Func<nint, int, int, float, IGPUOverlayDevice> createDevice, TimeSpan shutdownTimeout)
    {
        _content = content;
        _clock = clock;
        _createDevice = createDevice;
        _shutdownTimeout = shutdownTimeout;
        _windowProc = OnWindowMessage;
        _thread = new Thread(Run) { IsBackground = true, Name = "AutoInstrument GPU overlay" };
        try
        {
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        catch
        {
            _wake.Dispose();
            _content.Dispose();
            throw;
        }
    }

    public Exception? Failure => Volatile.Read(ref _failure);
    public GPUOverlayStatistics Statistics => _statistics.Capture();
    public bool HasExited => !_thread.IsAlive;

    /// <summary>The shared GameWindowMonitor supplies physical client bounds and DPI.</summary>
    public void Update(in GameWindowSnapshot target, bool contentChanged)
    {
        bool visible = target.CanCapture;
        var state = visible
            ? new WindowState(target.ClientScreenRect, (float)(target.DPIScale * 96), true)
            : new WindowState(Rectangle.Empty, 96, false);
        lock (_signalGate)
        {
            if (_closing || (_desired == state && !contentChanged))
                return;
            Volatile.Write(ref _desired, state);
            Interlocked.Exchange(ref _dirty, 1);
            _wake.Set();
        }
    }

    private void Run()
    {
        string className = $"BetterPetitPlanet.AutoInstrument.GPUOverlay.{Guid.NewGuid():N}";
        nint instance = NativeWindow.GetModuleHandle(null);
        nint previousDPI = NativeWindow.SetThreadDPIAwarenessContext(-4);
        nint window = 0;
        bool registered = false;
        IGPUOverlayDevice? device = null;
        try
        {
            var windowClass = new NativeWindow.WindowClass
            {
                Size = (uint)Marshal.SizeOf<NativeWindow.WindowClass>(),
                Proc = _windowProc,
                Instance = instance,
                ClassName = className
            };
            NativeWindow.Check(NativeWindow.RegisterClassEx(ref windowClass) != 0);
            registered = true;
            window = NativeWindow.CreateWindowEx(NativeWindow.ExtendedStyle, className, "",
                NativeWindow.Popup, 0, 0, 0, 0, 0, 0, instance, 0);
            NativeWindow.Check(window != 0);
            NativeWindow.InitializeTransparency(window);

            nint[] idleHandles = [_wake.SafeWaitHandle.DangerousGetHandle()];
            nint[] renderingHandles = [0, idleHandles[0]];
            int retries = 0, stableFrames = 0;
            long? frameWaitStartedAt = null;
            while (!_stopping)
            {
                PumpMessages();
                if (_stopping)
                    break;

                var state = Volatile.Read(ref _desired);
                ApplyWindowState(window, state);
                if (!state.Visible || (!_recreate &&
                    !_content.NeedsContinuousRender && Volatile.Read(ref _dirty) == 0))
                {
                    frameWaitStartedAt = null;
                    NativeWindow.Wait(idleHandles, uint.MaxValue);
                    continue;
                }

                try
                {
                    if (_recreate)
                    {
                        DestroyDevice(ref device);
                        _recreate = false;
                        frameWaitStartedAt = null;
                    }
                    float dpi = state.DotsPerInch > 0 ? state.DotsPerInch : 96;
                    if (device is null)
                    {
                        device = _createDevice(window, state.Bounds.Width, state.Bounds.Height, dpi);
                        _content.OnDeviceCreated(device.Context);
                        _statistics.RecordDeviceCreation();
                    }

                    renderingHandles[0] = device.FrameLatencyHandle;
                    frameWaitStartedAt ??= Stopwatch.GetTimestamp();
                    if (NativeWindow.Wait(renderingHandles, FrameLatencyWaitMs) != 0)
                    {
                        // Window messages and publications can interrupt individual waits during a stall.
                        if (!_stopping && Stopwatch.GetElapsedTime(frameWaitStartedAt.Value) >= DeviceHealthCheckInterval)
                        {
                            frameWaitStartedAt = Stopwatch.GetTimestamp();
                            int removalReason = device.GetDeviceRemovedReason();
                            if (removalReason < 0)
                                throw new DeviceRemovedException(removalReason);
                        }
                        continue;
                    }
                    frameWaitStartedAt = null;
                    Interlocked.Exchange(ref _dirty, 0);
                    if (_stopping)
                        break;
                    // If the wait spanned a move, visibility change or resize, process the new state first.
                    if (state != Volatile.Read(ref _desired))
                    {
                        Interlocked.Exchange(ref _dirty, 1);
                        continue;
                    }
                    device.Resize(state.Bounds.Width, state.Bounds.Height, dpi);
                    Draw(device, state.Bounds.Size, dpi);
                    if (++stableFrames >= 120)
                    {
                        retries = 0;
                        stableFrames = 0;
                    }
                }
                catch (Exception error) when (IsDeviceLost(error) && ++retries <= DeviceRecoveryLimit)
                {
                    stableFrames = 0;
                    frameWaitStartedAt = null;
                    DestroyDevice(ref device);
                    Interlocked.Exchange(ref _dirty, 1);
                    NativeWindow.Wait(idleHandles, 100);
                }
            }
        }
        catch (Exception error)
        {
            RecordFailure(error);
        }
        finally
        {
            try { DestroyDevice(ref device); }
            catch (Exception error) { RecordFailure(error); }
            try { _content.Dispose(); }
            catch (Exception error) { RecordFailure(error); }
            if (window != 0)
                NativeWindow.DestroyWindow(window);
            if (registered)
                NativeWindow.UnregisterClass(className, instance);
            if (previousDPI != 0)
                NativeWindow.SetThreadDPIAwarenessContext(previousDPI);
            lock (_signalGate)
            {
                _stopping = _closing = true;
                _wake.Dispose();
            }
        }
    }

    private void Draw(IGPUOverlayDevice device, Size size, float dotsPerInch)
    {
        long start = Stopwatch.GetTimestamp();
        device.Begin();
        try
        {
            _content.Render(new(device.Context, size.Width * 96 / dotsPerInch, size.Height * 96 / dotsPerInch,
                _clock.GetTimestamp()));
        }
        finally
        {
            device.End();
        }
        long rendered = Stopwatch.GetTimestamp();
        device.Present();
        _statistics.Record(Stopwatch.GetElapsedTime(start, rendered).TotalMilliseconds,
            Stopwatch.GetElapsedTime(rendered).TotalMilliseconds);
    }

    private void ApplyWindowState(nint window, WindowState state)
    {
        if (_applied == state)
            return;

        if (state.Visible)
        {
            var bounds = state.Bounds;
            NativeWindow.Check(NativeWindow.SetWindowPos(window, -1, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                NativeWindow.NoActivate | NativeWindow.Show));
        }
        else if (_applied?.Visible == true)
        {
            NativeWindow.ShowWindow(window, 0);
        }
        _applied = state;
    }

    private void PumpMessages()
    {
        while (NativeWindow.PeekMessage(out var message, 0, 0, 0, 1))
        {
            if (message.Id == NativeWindow.Quit)
            {
                _stopping = true;
                return;
            }
            NativeWindow.TranslateMessage(ref message);
            NativeWindow.DispatchMessage(ref message);
        }
    }

    private nint OnWindowMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        switch (message)
        {
            case NativeWindow.HitTest: return -1; // HTTRANSPARENT
            case NativeWindow.MouseActivate: return 3; // MA_NOACTIVATE
            case NativeWindow.EraseBackground: return 1;
            case NativeWindow.Close:
                _stopping = true;
                return 0;
            case NativeWindow.DisplayChange:
                _recreate = true;
                Interlocked.Exchange(ref _dirty, 1);
                return 0;
            case NativeWindow.DPIChange:
                Interlocked.Exchange(ref _dirty, 1);
                return 0;
            default:
                return NativeWindow.DefWindowProc(window, message, wParam, lParam);
        }
    }

    private void DestroyDevice(ref IGPUOverlayDevice? device)
    {
        if (device is not { } current)
            return;

        device = null;
        try { _content.OnDeviceDestroyed(); }
        finally { current.Dispose(); }
    }

    private static bool IsDeviceLost(Exception error) => error is DeviceRemovedException ||
        unchecked((uint)error.HResult) is 0x887A0005 or 0x887A0006 or 0x887A0007 or 0x887A0020 or 0x8899000C;

    private void RecordFailure(Exception error) => Interlocked.CompareExchange(ref _failure, error, null);

    public void Dispose()
    {
        lock (_signalGate)
        {
            if (!_closing)
            {
                _stopping = _closing = true;
                _wake.Set();
            }
        }

        if (Thread.CurrentThread != _thread && !_thread.Join(_shutdownTimeout))
            RecordFailure(new TimeoutException("AutoInstrument.Overlay.ShutdownTimedOut"));
    }

    private sealed record WindowState(Rectangle Bounds, float DotsPerInch, bool Visible);

    private sealed class DeviceRemovedException(int reason)
        : ExternalException("AutoInstrument.Overlay.DeviceRemoved", reason);
}
