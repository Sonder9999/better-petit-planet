using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using BetterPetitPlanet.Core.Process;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Box = Vortice.Mathematics.Box;

namespace BetterPetitPlanet.Capture;

internal sealed class WGCCaptureBackend : CaptureBackend
{
    private const int BufferCount = 2;
    private static readonly TimeSpan ResizeFrameTimeout = TimeSpan.FromMilliseconds(250);
    private readonly object _sessionGate = new();
    private readonly TaskScheduler _frameScheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, 1).ExclusiveScheduler;
    private readonly DirectXPixelFormat _captureFormat;
    private readonly Format _outputFormat;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private WGCReadback? _readback;
    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _hdrInput;
    private ID3D11ComputeShader? _hdrShader;
    private ID3D11ShaderResourceView? _hdrSource;
    private SizeInt32 _poolSize;
    private Size _hdrInputSize;
    private long? _resizedAt;

    public WGCCaptureBackend(GameWindowSnapshot window, bool convertHDR, CaptureTimeline timeline)
        : base(window, CaptureBackendKind.WGC, timeline, convertHDR)
    {
        _captureFormat = convertHDR ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        _outputFormat = convertHDR ? Format.R8G8B8A8_UNorm : Format.B8G8R8A8_UNorm;
        try
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                throw new PlatformNotSupportedException("Windows Graphics Capture is unavailable.");
            }

            _item = WGCInterop.CreateItem(Window);
            (_device, _context) = WGCInterop.CreateDevice();

            _readback = new WGCReadback(_device, _context, _outputFormat);
            _winrtDevice = WGCInterop.WrapDevice(_device);
            if (convertHDR)
            {
                _hdrShader = HDRToSDRShader.Create(_device);
            }

            _item.Closed += OnItemClosed;
            StartSession(_item.Size);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public override void Refresh(GameWindowSnapshot window)
    {
        base.Refresh(window);
        lock (_sessionGate)
        {
            SizeInt32 size;
            lock (Gate)
            {
                if (IsStopped)
                {
                    return;
                }
                var deviceStatus = _device!.DeviceRemovedReason;
                if (deviceStatus.Failure)
                {
                    SetFault(CaptureReasonCode.DeviceLost, new InvalidOperationException($"D3D11 device removed ({deviceStatus})."));
                    return;
                }
                if (_resizedAt is not { } resizedAt || Clock.GetElapsedTime(resizedAt) < ResizeFrameTimeout)
                {
                    return;
                }
                _resizedAt = null;
                size = _poolSize;
            }

            // A resize can be the compositor's last update. A new session requests an initial frame.
            // Close outside Gate because Windows can wait for a pending FrameArrived callback.
            try
            {
                CloseSession();
                StartSession(size);
            }
            catch (Exception ex)
            {
                lock (Gate)
                {
                    SetFault(CaptureReasonCode.BackendRefreshFailed, ex);
                }
            }
        }
    }

    private void StartSession(SizeInt32 size)
    {
        var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice!, _captureFormat, BufferCount, size);
        lock (Gate)
        {
            _pool = pool;
            _poolSize = size;
        }
        pool.FrameArrived += OnFrameArrived;
        _session = pool.CreateCaptureSession(_item!);
        WGCInterop.ConfigureSession(_session);
        _session.StartCapture();
    }

    private void CloseSession()
    {
        Direct3D11CaptureFramePool? pool;
        lock (Gate)
        {
            pool = _pool;
            _pool = null;
            InvalidateFrame();
        }
        if (pool is not null)
        {
            CloseWinRt(() => pool.FrameArrived -= OnFrameArrived);
        }
        if (_session is not null)
        {
            CloseWinRt(_session.Dispose);
            _session = null;
        }
        if (pool is not null)
        {
            CloseWinRt(pool.Dispose);
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        // On Windows 10 the callback can hold the D3D device lock while a reader
        // holds Gate and needs that device. Leave the callback before waiting on
        // Gate. Keep arrival order and include queue time in the frame age.
        var captured = GetCaptureTime();
        _ = Task.Factory.StartNew(() => ProcessFrame(sender, captured), CancellationToken.None,
            TaskCreationOptions.DenyChildAttach, _frameScheduler);
    }

    private void ProcessFrame(Direct3D11CaptureFramePool sender, CaptureTime captured)
    {
        lock (Gate)
        {
            if (IsStopped || sender != _pool)
            {
                return;
            }

            try
            {
                SizeInt32 size;
                using (var frame = sender.TryGetNextFrame())
                {
                    if (frame is null)
                    {
                        return;
                    }

                    if (!TryObserveGeometry(out var geometry))
                    {
                        InvalidateFrame();
                        return;
                    }

                    size = frame.ContentSize;
                    if (size.Width <= 0 || size.Height <= 0)
                    {
                        InvalidateFrame();
                        return;
                    }

                    if (size.Width == _poolSize.Width && size.Height == _poolSize.Height)
                    {
                        CopyClientFrame(frame, geometry, new Size(size.Width, size.Height), captured);
                        return;
                    }
                }

                // Return the current frame before resizing its pool.
                InvalidateFrame();
                sender.Recreate(_winrtDevice!, _captureFormat, BufferCount, size);
                _poolSize = size;
                _resizedAt = Clock.GetTimestamp();
            }
            catch (Exception ex)
            {
                SetFault(_device!.DeviceRemovedReason.Failure
                    ? CaptureReasonCode.DeviceLost : CaptureReasonCode.FrameProcessingFailed, ex);
            }
        }
    }

    private void CopyClientFrame(Direct3D11CaptureFrame frame, WindowGeometry geometry, Size contentSize, CaptureTime captured)
    {
        if (!WGCInterop.TryGetExtendedFrameBounds(Window, out var extendedBounds) ||
            !WGCInterop.TryCalculateCrop(geometry.ClientScreenRect, extendedBounds, contentSize, out var crop))
        {
            InvalidateFrame();
            return;
        }

        using var source = WGCInterop.GetTexture(frame.Surface);
        var description = source.Description;
        if (crop.Right > description.Width || crop.Bottom > description.Height)
        {
            InvalidateFrame();
            return;
        }

        // A pinned slot is never overwritten, including while a newer size is being captured.
        if (GetWritableSlot() is not { } slot)
        {
            return;
        }

        var surface = GetSurface(slot, crop.Size);
        if (_hdrShader is not null)
        {
            EnsureHDRInput(crop.Size);
            CopyRegion(source, _hdrInput!, crop);
            HDRToSDRShader.Dispatch(_context!, _hdrShader, _hdrSource!, surface.HDRDestination!, crop.Width, crop.Height);
        }
        else
        {
            CopyRegion(source, surface.Texture, crop);
        }

        _device!.DeviceRemovedReason.CheckError();
        _resizedAt = null;
        if (TryObserveGeometry(out var current) && current == geometry)
        {
            Publish(slot, geometry, captured);
        }
    }

    private WGCSurface GetSurface(FrameSlot slot, Size size)
    {
        if (slot.Surface is WGCSurface surface && surface.Size == size)
        {
            return surface;
        }

        slot.Surface?.Dispose();
        slot.Surface = null;
        var bindFlags = BindFlags.ShaderResource | (_hdrShader is null ? BindFlags.None : BindFlags.UnorderedAccess);
        var texture = CreateTexture(size, _outputFormat, bindFlags);
        ID3D11ShaderResourceView? sourceView = null;
        ID3D11UnorderedAccessView? hdrDestination = null;
        try
        {
            sourceView = _device!.CreateShaderResourceView(texture);
            hdrDestination = _hdrShader is null ? null : _device.CreateUnorderedAccessView(texture);
            surface = new WGCSurface(texture, sourceView, hdrDestination, size);
            slot.Surface = surface;
            return surface;
        }
        catch
        {
            hdrDestination?.Dispose();
            sourceView?.Dispose();
            texture.Dispose();
            throw;
        }
    }

    private void EnsureHDRInput(Size size)
    {
        if (_hdrInput is not null && size == _hdrInputSize)
        {
            return;
        }
        _hdrSource?.Dispose();
        _hdrSource = null;
        _hdrInput?.Dispose();
        _hdrInput = null;
        _hdrInput = CreateTexture(size, Format.R16G16B16A16_Float, BindFlags.ShaderResource);
        _hdrSource = _device!.CreateShaderResourceView(_hdrInput);
        _hdrInputSize = size;
    }

    private ID3D11Texture2D CreateTexture(Size size, Format format, BindFlags flags) =>
        _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)size.Width,
            Height = (uint)size.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            BindFlags = flags,
            Usage = ResourceUsage.Default
        });

    private void CopyRegion(ID3D11Texture2D source, ID3D11Texture2D destination, Rectangle roi)
    {
        var box = new Box(roi.Left, roi.Top, 0, roi.Right, roi.Bottom, 1);
        _context!.CopySubresourceRegion(destination, 0, 0, 0, 0, source, 0, box);
    }

    protected override bool SupportsScaledReadback(Size outputSize) =>
        outputSize.Width <= ID3D11Resource.MaximumTexture2DSize && outputSize.Height <= ID3D11Resource.MaximumTexture2DSize;

    protected override byte[] ReadPixels(FrameSlot slot, Rectangle roi, Size readbackSize)
    {
        var surface = (WGCSurface)slot.Surface!;
        // Scene, tool and stamina probes read many small regions from one pinned
        // frame. Avoid a separate GPU synchronization for every probe. Only the
        // private scratch buffer is reused, never pixels handed to callers.
        var size = surface.Size;
        if ((long)size.Width * size.Height <= 4_194_304 &&
            (surface.ReadSequence == slot.Info.FrameSeq || (long)readbackSize.Width * readbackSize.Height <= 262_144))
        {
            if (surface.ReadSequence != slot.Info.FrameSeq)
            {
                var full = _readback!.Stage(surface.Texture, surface.SourceView, new Rectangle(Point.Empty, size), size);
                surface.Pixels = _readback.ReadPixels(full, size, surface.Pixels);
                surface.ReadSequence = slot.Info.FrameSeq;
            }
            int stride = readbackSize.Width * CaptureFrame.BytesPerPixel;
            var pixels = new byte[stride * readbackSize.Height];
            var source = MemoryMarshal.Cast<byte, int>(surface.Pixels.AsSpan());
            var output = MemoryMarshal.Cast<byte, int>(pixels.AsSpan());
            int[]? columns = null;
            if (roi.Width != readbackSize.Width)
            {
                columns = new int[readbackSize.Width];
                for (int x = 0; x < columns.Length; x++)
                    columns[x] = (int)((long)x * roi.Width / columns.Length);
            }
            for (int row = 0; row < readbackSize.Height; row++)
            {
                int y = roi.Top + (int)((long)row * roi.Height / readbackSize.Height);
                var from = source.Slice(y * size.Width + roi.Left, roi.Width);
                var to = output.Slice(row * readbackSize.Width, readbackSize.Width);
                if (columns is null)
                    from.CopyTo(to);
                else
                    for (int x = 0; x < to.Length; x++)
                        to[x] = from[columns[x]];
            }
            return pixels;
        }
        var staging = _readback!.Stage(surface.Texture, surface.SourceView, roi, readbackSize);
        return _readback.ReadPixels(staging, readbackSize);
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        lock (Gate)
        {
            SetFault(CaptureReasonCode.TargetClosed);
        }
    }

    private void ReleaseTextures()
    {
        _hdrSource?.Dispose();
        _hdrSource = null;
        _hdrInput?.Dispose();
        _hdrInput = null;
        _readback?.Dispose();
        _readback = null;
    }

    protected override void DisposeResources()
    {
        lock (_sessionGate)
        {
            if (_item is not null)
            {
                CloseWinRt(() => _item.Closed -= OnItemClosed);
            }
            CloseSession();
            if (_winrtDevice is not null)
            {
                CloseWinRt(_winrtDevice.Dispose);
            }
            ReleaseTextures();
            _hdrShader?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
        }
    }

    private static void CloseWinRt(Action close)
    {
        try
        {
            close();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("WGC resource close failed: {0}", ex.Message);
        }
    }

    private sealed record WGCSurface(ID3D11Texture2D Texture, ID3D11ShaderResourceView SourceView,
        ID3D11UnorderedAccessView? HDRDestination, Size Size) : IDisposable
    {
        public long ReadSequence { get; set; } = -1;
        public byte[]? Pixels { get; set; }

        public void Dispose()
        {
            HDRDestination?.Dispose();
            SourceView.Dispose();
            Texture.Dispose();
        }
    }
}
