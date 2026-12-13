using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;
using BetterPetitPlanet.GameCapture.Graphics.Helpers;
using SharpDX.Direct3D11;
using Vanara.PInvoke;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using OpenCvSharp;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace BetterPetitPlanet.GameCapture.Graphics;

public class GraphicsCapture(bool captureHdr = false) : IGameCapture
{
    /// <summary>
    /// 可选诊断日志回调（由上层接入 Serilog），避免 WGC 内部异常被 Debug.WriteLine 静默吞掉。
    /// </summary>
    public static Action<string>? DiagnosticLog { get; set; }

    private static readonly object WgcDispatcherLock = new();
    private static Dispatcher? _wgcDispatcher;

    private static Dispatcher? GetOrCreateWgcDispatcher()
    {
        var existing = Volatile.Read(ref _wgcDispatcher);
        if (existing != null && !existing.HasShutdownStarted && !existing.HasShutdownFinished)
        {
            return existing;
        }

        lock (WgcDispatcherLock)
        {
            if (_wgcDispatcher != null && !_wgcDispatcher.HasShutdownStarted && !_wgcDispatcher.HasShutdownFinished)
            {
                return _wgcDispatcher;
            }

            using var ready = new ManualResetEventSlim(false);
            Dispatcher? created = null;
            var thread = new Thread(() =>
            {
                created = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                Name = "WgcCaptureDispatcher",
                IsBackground = true
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (!ready.Wait(TimeSpan.FromSeconds(3)) || created == null)
            {
                ReportDiagnostic("WGC 专用 STA Dispatcher 启动超时，回退当前线程执行");
                return null;
            }

            Volatile.Write(ref _wgcDispatcher, created);
            return created;
        }
    }

    private static void RunOnWgcThread(Action action, bool bestEffortTimeout = false)
    {
        var dispatcher = GetOrCreateWgcDispatcher();
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (bestEffortTimeout)
        {
            var op = dispatcher.BeginInvoke(action);
            if (op.Wait(TimeSpan.FromSeconds(2)) != DispatcherOperationStatus.Completed)
            {
                action();
            }
            return;
        }

        dispatcher.Invoke(action);
    }

    private static void ReportDiagnostic(string message)
    {
        Debug.WriteLine($"[GraphicsCapture] {message}");
        try
        {
            DiagnosticLog?.Invoke(message);
        }
        catch
        {
        }
    }

    private nint _hWnd;

    private Direct3D11CaptureFramePool? _captureFramePool;
    private GraphicsCaptureItem? _captureItem;
    private GraphicsCaptureSession? _captureSession;
    private IDirect3DDevice? _d3dDevice;

    public bool IsCapturing { get; private set; }

    private ResourceRegion? _region;
    private RECT? _captureRect;

    // HDR相关
    private bool _isHdrEnabled = captureHdr;
    private DirectXPixelFormat _pixelFormat;
    private Texture2D? _hdrOutputTexture;
    private ComputeShader? _hdrComputeShader;

    // GPU 画面常驻纹理（仅存显存，VRAM to VRAM Blit，不触发 CPU 回读）
    private Texture2D? _clientGpuTexture;
    private readonly object _d3dSyncLock = new();

    // 局部 ROI 与全画幅 Staging 纹理缓存池，按 (Width, Height) 复用，避免重复显存分配
    private readonly Dictionary<(int Width, int Height), Texture2D> _stagingCache = new();

    // 全帧 CPU 缓存（供同一帧内可能存在的重复 Capture 调用复用）
    private GameCaptureFrame? _cachedFullFrame;
    private long _cachedFrameIndex = -1;
    private long _frameIndex;

    // Surface 大小
    private int _surfaceWidth;
    private int _surfaceHeight;

    private long _lastFrameTime;
    private long _lastErrorLogTickMs;
    private readonly Stopwatch _frameTimer = new();

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    public void Start(nint hWnd, Dictionary<string, object>? settings = null)
    {
        RunOnWgcThread(() => StartCore(hWnd));
    }

    private void StartCore(nint hWnd)
    {
        StopCore();
        lock (_d3dSyncLock)
        {
            try
            {
                _hWnd = hWnd;
                (_region, _captureRect) = GetGameScreenInfo(hWnd);

                _captureItem = CaptureHelper.CreateItemForWindow(_hWnd);
                if (_captureItem == null)
                {
                    throw new InvalidOperationException("Failed to create capture item.");
                }

                _surfaceWidth = _captureItem.Size.Width;
                _surfaceHeight = _captureItem.Size.Height;

                // 创建D3D设备
                _d3dDevice = Direct3D11Helper.CreateDevice();

                // 在专用 STA Dispatcher 线程上使用 Create 兼容 Win10/Win11 WGC 帧回调，
                // 避免 CreateFreeThreaded 在部分 Win10 环境下 FrameArrived 不派发或跨线程 D3D11 异常。
                try
                {
                    if (!_isHdrEnabled)
                    {
                        throw new Exception();
                    }

                    _pixelFormat = DirectXPixelFormat.R16G16B16A16Float;
                    _captureFramePool = Direct3D11CaptureFramePool.Create(
                        _d3dDevice,
                        _pixelFormat,
                        2,
                        _captureItem.Size);
                }
                catch (Exception)
                {
                    // Fallback
                    _pixelFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;
                    _captureFramePool = Direct3D11CaptureFramePool.Create(
                        _d3dDevice,
                        _pixelFormat,
                        2,
                        _captureItem.Size);
                    _isHdrEnabled = false;
                }

                _captureItem.Closed += CaptureItemOnClosed;
                _captureFramePool.FrameArrived += OnFrameArrived;

                _captureSession = _captureFramePool.CreateCaptureSession(_captureItem);
                if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession",
                        nameof(GraphicsCaptureSession.IsCursorCaptureEnabled)))
                {
                    _captureSession.IsCursorCaptureEnabled = false;
                }

                if (ApiInformation.IsWriteablePropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession",
                        nameof(GraphicsCaptureSession.IsBorderRequired)))
                {
                    _captureSession.IsBorderRequired = false;
                }

                _lastFrameTime = 0;
                _frameIndex = 0;
                _cachedFrameIndex = -1;
                _frameTimer.Restart();
                _captureSession.StartCapture();
                IsCapturing = true;
            }
            catch
            {
                StopCore();
                throw;
            }
        }
    }

    /// <summary>
    /// 从 DwmGetWindowAttribute 的矩形截取出 GetClientRect 的矩形（游戏区域）
    /// </summary>
    private static (ResourceRegion? Region, RECT? CaptureRect) GetGameScreenInfo(nint hWnd)
    {
        if (!User32.GetClientRect(hWnd, out var clientRect) || clientRect.Width <= 0 || clientRect.Height <= 0)
        {
            return (null, null);
        }

        if (DwmApi.DwmGetWindowAttribute<RECT>(hWnd, DwmApi.DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var windowRect).Failed || windowRect.Width <= 0 || windowRect.Height <= 0)
        {
            return (null, null);
        }

        POINT point = default;
        User32.ClientToScreen(hWnd, ref point);

        int regLeft = point.X > windowRect.Left ? point.X - windowRect.Left : 0;
        int regTop = point.Y > windowRect.Top ? point.Y - windowRect.Top : 0;

        // 无边框全屏/置顶窗口（客户区与窗口边界完全一致）无需裁切
        if (regLeft == 0 && regTop == 0 && clientRect.Width == windowRect.Width && clientRect.Height == windowRect.Height)
        {
            return (null, windowRect);
        }

        ResourceRegion region = new()
        {
            Left = regLeft,
            Top = regTop,
            Right = regLeft + clientRect.Width,
            Bottom = regTop + clientRect.Height,
            Front = 0,
            Back = 1
        };

        var captureRect = new RECT(point.X, point.Y, point.X + clientRect.Width, point.Y + clientRect.Height);
        return (region, captureRect);
    }

    private Texture2D ProcessHdrTexture(Texture2D hdrTexture)
    {
        var device = hdrTexture.Device;
        var context = device.ImmediateContext;

        var width = hdrTexture.Description.Width;
        var height = hdrTexture.Description.Height;

        _hdrOutputTexture ??= Direct3D11Helper.CreateOutputTexture(device, width, height);
        _hdrComputeShader ??= new ComputeShader(device, ShaderBytecode.Compile(HdrToSdrShader.Content, "CS_HDRtoSDR", "cs_5_0"));

        using var inputSrv = new ShaderResourceView(device, hdrTexture);
        using var outputUav = new UnorderedAccessView(device, _hdrOutputTexture);

        context.ComputeShader.Set(_hdrComputeShader);
        context.ComputeShader.SetShaderResource(0, inputSrv);
        context.ComputeShader.SetUnorderedAccessView(0, outputUav);

        var threadGroupCountX = (int)Math.Ceiling(width / 16.0);
        var threadGroupCountY = (int)Math.Ceiling(height / 16.0);

        context.Dispatch(threadGroupCountX, threadGroupCountY, 1);

        return _hdrOutputTexture;
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_hWnd == 0) return;

        using var frame = sender.TryGetNextFrame();
        if (frame == null) return;

        // 限制最高处理帧率为62fps
        if (_frameTimer.ElapsedMilliseconds - _lastFrameTime < 16)
        {
            return;
        }
        _lastFrameTime = _frameTimer.ElapsedMilliseconds;

        var captureSize = _captureItem?.Size;
        if (captureSize == null) return;

        // 检查帧大小是否变化
        if (captureSize.Value.Width != _surfaceWidth || captureSize.Value.Height != _surfaceHeight)
        {
            if (User32.IsIconic(_hWnd))
                return;

            lock (_d3dSyncLock)
            {
                _captureFramePool?.Recreate(
                    _d3dDevice,
                    _pixelFormat,
                    2,
                    captureSize.Value
                );
                DisposeGpuResources();
                _surfaceWidth = captureSize.Value.Width;
                _surfaceHeight = captureSize.Value.Height;
                (_region, _captureRect) = GetGameScreenInfo(_hWnd);
            }
            return;
        }

        lock (_d3dSyncLock)
        {
            try
            {
                using var surfaceTexture = Direct3D11Helper.CreateSharpDXTexture2D(frame.Surface);
                var sourceTexture = _isHdrEnabled ? ProcessHdrTexture(surfaceTexture) : surfaceTexture;
                var d3dDevice = surfaceTexture.Device;

                int srcW = sourceTexture.Description.Width;
                int srcH = sourceTexture.Description.Height;

                ResourceRegion? clampedRegion = null;
                int clientW;
                int clientH;

                if (_region != null)
                {
                    int left = Math.Clamp(_region.Value.Left, 0, Math.Max(0, srcW - 1));
                    int top = Math.Clamp(_region.Value.Top, 0, Math.Max(0, srcH - 1));
                    int right = Math.Clamp(_region.Value.Right, left + 1, srcW);
                    int bottom = Math.Clamp(_region.Value.Bottom, top + 1, srcH);
                    clientW = right - left;
                    clientH = bottom - top;
                    clampedRegion = new ResourceRegion
                    {
                        Left = left,
                        Top = top,
                        Right = right,
                        Bottom = bottom,
                        Front = 0,
                        Back = 1
                    };
                }
                else
                {
                    clientW = Math.Min(frame.ContentSize.Width, srcW);
                    clientH = Math.Min(frame.ContentSize.Height, srcH);
                }

                if (clientW <= 0 || clientH <= 0) return;

                if (_clientGpuTexture == null || _clientGpuTexture.Description.Width != clientW || _clientGpuTexture.Description.Height != clientH)
                {
                    _clientGpuTexture?.Dispose();
                    _clientGpuTexture = new Texture2D(d3dDevice, new Texture2DDescription
                    {
                        Width = clientW,
                        Height = clientH,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        Usage = ResourceUsage.Default,
                        SampleDescription = new SampleDescription(1, 0),
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.None,
                        OptionFlags = ResourceOptionFlags.None
                    });
                }

                // GPU 到 GPU 局部 Blit：在显存内完成客户区裁切，耗时 < 0.05ms，绝不阻塞 CPU/PCI-e
                if (clampedRegion != null)
                {
                    d3dDevice.ImmediateContext.CopySubresourceRegion(sourceTexture, 0, clampedRegion, _clientGpuTexture, 0, 0, 0, 0);
                }
                else if (clientW != srcW || clientH != srcH)
                {
                    var fullRegion = new ResourceRegion(0, 0, 0, clientW, clientH, 1);
                    d3dDevice.ImmediateContext.CopySubresourceRegion(sourceTexture, 0, fullRegion, _clientGpuTexture, 0, 0, 0, 0);
                }
                else
                {
                    d3dDevice.ImmediateContext.CopyResource(sourceTexture, _clientGpuTexture);
                }

                _frameIndex++;
                if (_cachedFullFrame != null && _cachedFrameIndex != _frameIndex)
                {
                    _cachedFullFrame.Dispose();
                    _cachedFullFrame = null;
                }
            }
            catch (SharpDXException e)
            {
                ReportThrottledError($"OnFrameArrived SharpDXException: {e.Descriptor} (0x{e.HResult:X8})");
                if (e.ResultCode == SharpDX.DXGI.ResultCode.DeviceRemoved ||
                    e.ResultCode == SharpDX.DXGI.ResultCode.DeviceReset)
                {
                    Direct3D11Helper.ResetDevice();
                }
            }
            catch (Exception e)
            {
                ReportThrottledError($"OnFrameArrived Exception: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// 基于 Direct3D11 CopySubresourceRegion 实现的 GPU 局部 ROI 回读。
    /// 仅将请求的局部矩形从显存复制至 Staging 纹理，节省 90% 以上显存带宽与 CPU 格式转换开销。
    /// </summary>
    public GameCaptureFrame? CaptureRoi(Rect roi)
    {
        if (!IsCapturing || _hWnd == 0) return null;

        lock (_d3dSyncLock)
        {
            if (!IsCapturing || _clientGpuTexture == null || _d3dDevice == null) return null;

            int clientW = _clientGpuTexture.Description.Width;
            int clientH = _clientGpuTexture.Description.Height;
            if (clientW <= 0 || clientH <= 0) return null;

            int rx = Math.Clamp(roi.X, 0, clientW - 1);
            int ry = Math.Clamp(roi.Y, 0, clientH - 1);
            int rw = Math.Clamp(roi.Width, 1, clientW - rx);
            int rh = Math.Clamp(roi.Height, 1, clientH - ry);

            var srcRegion = new ResourceRegion
            {
                Left = rx,
                Top = ry,
                Right = rx + rw,
                Bottom = ry + rh,
                Front = 0,
                Back = 1
            };

            var staging = GetOrCreateStagingTexture(_clientGpuTexture.Device, rw, rh);
            var context = _clientGpuTexture.Device.ImmediateContext;

            try
            {
                context.CopySubresourceRegion(_clientGpuTexture, 0, srcRegion, staging, 0, 0, 0, 0);
                var dataBox = context.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
                try
                {
                    using var rawMat = Mat.FromPixelData(rh, rw, MatType.CV_8UC4, dataBox.DataPointer, dataBox.RowPitch);
                    var bgrMat = rawMat.CvtColor(ColorConversionCodes.BGRA2BGR);
                    double dpiScale = GetCurrentDpiScale();
                    return new GameCaptureFrame(
                        bgrMat,
                        _captureRect,
                        new Rect(rx, ry, rw, rh),
                        new OpenCvSharp.Size(clientW, clientH),
                        DateTime.UtcNow,
                        Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency,
                        _isHdrEnabled,
                        dpiScale);
                }
                finally
                {
                    context.UnmapSubresource(staging, 0);
                }
            }
            catch (SharpDXException ex)
            {
                Debug.WriteLine($"SharpDXException in CaptureRoi: {ex.Descriptor}");
                return null;
            }
        }
    }

    /// <summary>
    /// 全画幅按需捕获。仅当调用方显式需要全屏画面时才执行 GPU 到 CPU 映射。
    /// </summary>
    public GameCaptureFrame? Capture()
    {
        if (!IsCapturing || _hWnd == 0) return null;

        lock (_d3dSyncLock)
        {
            if (!IsCapturing || _clientGpuTexture == null || _d3dDevice == null) return null;

            int clientW = _clientGpuTexture.Description.Width;
            int clientH = _clientGpuTexture.Description.Height;
            if (clientW <= 0 || clientH <= 0) return null;

            if (_cachedFullFrame != null && !_cachedFullFrame.Frame.Empty() && _cachedFrameIndex == _frameIndex)
            {
                return new GameCaptureFrame(
                    _cachedFullFrame.Frame.Clone(),
                    _cachedFullFrame.CaptureRect,
                    _cachedFullFrame.RoiRect,
                    _cachedFullFrame.OriginalWindowSize,
                    _cachedFullFrame.CaptureTimestamp,
                    _cachedFullFrame.MonotonicTimestampMs,
                    _cachedFullFrame.IsHdr,
                    _cachedFullFrame.DpiScale);
            }

            var staging = GetOrCreateStagingTexture(_clientGpuTexture.Device, clientW, clientH);
            var context = _clientGpuTexture.Device.ImmediateContext;

            try
            {
                context.CopyResource(_clientGpuTexture, staging);
                var dataBox = context.MapSubresource(staging, 0, MapMode.Read, MapFlags.None);
                try
                {
                    using var rawMat = Mat.FromPixelData(clientH, clientW, MatType.CV_8UC4, dataBox.DataPointer, dataBox.RowPitch);
                    var bgrMat = rawMat.CvtColor(ColorConversionCodes.BGRA2BGR);
                    double dpiScale = GetCurrentDpiScale();
                    var frame = new GameCaptureFrame(
                        bgrMat,
                        _captureRect,
                        new Rect(0, 0, clientW, clientH),
                        new OpenCvSharp.Size(clientW, clientH),
                        DateTime.UtcNow,
                        Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency,
                        _isHdrEnabled,
                        dpiScale);

                    _cachedFullFrame?.Dispose();
                    _cachedFullFrame = new GameCaptureFrame(
                        frame.Frame.Clone(),
                        frame.CaptureRect,
                        frame.RoiRect,
                        frame.OriginalWindowSize,
                        frame.CaptureTimestamp,
                        frame.MonotonicTimestampMs,
                        frame.IsHdr,
                        frame.DpiScale);
                    _cachedFrameIndex = _frameIndex;

                    return frame;
                }
                finally
                {
                    context.UnmapSubresource(staging, 0);
                }
            }
            catch (SharpDXException ex)
            {
                Debug.WriteLine($"SharpDXException in Capture: {ex.Descriptor}");
                return null;
            }
        }
    }

    private Texture2D GetOrCreateStagingTexture(Device device, int width, int height)
    {
        var key = (width, height);
        if (_stagingCache.TryGetValue(key, out var tex) && !tex.IsDisposed)
        {
            return tex;
        }

        if (_stagingCache.Count >= 8)
        {
            foreach (var t in _stagingCache.Values)
            {
                t.Dispose();
            }
            _stagingCache.Clear();
        }

        tex = new Texture2D(device, new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            Usage = ResourceUsage.Staging,
            SampleDescription = new SampleDescription(1, 0),
            BindFlags = BindFlags.None,
            CpuAccessFlags = CpuAccessFlags.Read,
            OptionFlags = ResourceOptionFlags.None
        });
        _stagingCache[key] = tex;
        return tex;
    }

    private double GetCurrentDpiScale()
    {
        if (_hWnd == 0 || !User32.IsWindow(_hWnd)) return 1.0;
        try
        {
            uint dpi = User32.GetDpiForWindow(_hWnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    private void DisposeGpuResources()
    {
        _clientGpuTexture?.Dispose();
        _clientGpuTexture = null;
        foreach (var t in _stagingCache.Values)
        {
            t.Dispose();
        }
        _stagingCache.Clear();
        _cachedFullFrame?.Dispose();
        _cachedFullFrame = null;
        _hdrOutputTexture?.Dispose();
        _hdrOutputTexture = null;
    }

    private static void SafeWinRtCleanup(Action action)
    {
        try
        {
            action();
        }
        catch (System.Runtime.InteropServices.COMException ex)
            when (ex.HResult == unchecked((int)0x8001010E) || ex.HResult == unchecked((int)0x800706BA))
        {
            // Ignore RPC_E_WRONG_THREAD / RPC_S_SERVER_UNAVAILABLE during apartment teardown.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ReportThrottledError(string message)
    {
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastErrorLogTickMs);
        if (prev == 0 || now - prev >= 5_000)
        {
            Volatile.Write(ref _lastErrorLogTickMs, now);
            ReportDiagnostic(message);
        }
    }

    public void Stop()
    {
        RunOnWgcThread(StopCore, bestEffortTimeout: true);
    }

    private void StopCore()
    {
        lock (_d3dSyncLock)
        {
            IsCapturing = false;
            _hWnd = 0;
            _frameTimer.Reset();

            var item = _captureItem;
            var pool = _captureFramePool;
            var session = _captureSession;
            _captureItem = null;
            _captureFramePool = null;
            _captureSession = null;

            if (item != null)
            {
                SafeWinRtCleanup(() => item.Closed -= CaptureItemOnClosed);
            }
            if (pool != null)
            {
                SafeWinRtCleanup(() => pool.FrameArrived -= OnFrameArrived);
            }
            if (session != null)
            {
                SafeWinRtCleanup(session.Dispose);
            }
            if (pool != null)
            {
                SafeWinRtCleanup(pool.Dispose);
            }

            DisposeGpuResources();

            _hdrComputeShader?.Dispose();
            _hdrComputeShader = null;
            _d3dDevice?.Dispose();
            _d3dDevice = null;
            _captureRect = null;
            _region = null;
        }
    }

    private void CaptureItemOnClosed(GraphicsCaptureItem sender, object args)
    {
        StopCore();
    }
}
