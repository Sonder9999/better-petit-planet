using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Capture;

internal sealed class PrintWindowCaptureBackend(GameWindowSnapshot window, CaptureTimeline timeline)
    : CaptureBackend(window, CaptureBackendKind.PrintWindow, timeline)
{
    // A synchronous request can outlive its backend. Keep native calls bounded across replacements.
    private const int MaxPendingRequests = 2;
    private static readonly HashSet<nint> PendingWindows = [];
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(1);
    private long? _requestStarted;

    public override void Refresh(GameWindowSnapshot window)
    {
        base.Refresh(window);
        lock (Gate)
        {
            if (IsStopped)
            {
                return;
            }
            if (_requestStarted is { } start)
            {
                ExpireRequest(start);
                return;
            }
            if (GetWritableSlot() is not null)
            {
                QueueRequest();
            }
        }
    }

    private void QueueRequest()
    {
        bool queued = false;
        _requestStarted = Clock.GetTimestamp();
        try
        {
            queued = TryQueueRequest(Window, AcquireFrame);
        }
        finally
        {
            if (!queued)
            {
                _requestStarted = null;
            }
        }
    }

    internal static bool TryQueueRequest(nint window, Action acquire)
    {
        lock (PendingWindows)
        {
            if (PendingWindows.Count >= MaxPendingRequests || !PendingWindows.Add(window))
            {
                return false;
            }
        }

        try
        {
            if (ThreadPool.UnsafeQueueUserWorkItem(static request =>
            {
                try
                {
                    request.Acquire();
                }
                finally
                {
                    ReleaseRequest(request.Window);
                }
            }, (Window: window, Acquire: acquire), preferLocal: false))
            {
                return true;
            }
            throw new InvalidOperationException("Could not queue the PrintWindow request.");
        }
        catch
        {
            ReleaseRequest(window);
            throw;
        }
    }

    private static void ReleaseRequest(nint window)
    {
        lock (PendingWindows)
        {
            PendingWindows.Remove(window);
        }
    }

    private void AcquireFrame()
    {
        DIBSurface? buffer = null;
        // PrintWindow calls the target synchronously. The worker owns its DIB until the call returns.
        try
        {
            using var dpi = new PerMonitorDPIScope();
            WindowGeometry geometry;
            long generation;
            long started;
            lock (Gate)
            {
                if (IsStopped || _requestStarted is not { } request || ExpireRequest(request) ||
                    !TryObserveGeometry(out geometry))
                {
                    return;
                }
                started = request;
                generation = CurrentGeneration;
                // Only one worker runs per backend. Detach a non-readable slot so shutdown
                // can release all other surfaces without waiting for the native call.
                if (GetWritableSlot(allowLatest: false) is { } writable)
                {
                    buffer = (DIBSurface?)writable.Surface;
                    writable.Surface = null;
                }
            }
            if (IsHungAppWindow(Window))
            {
                lock (Gate)
                {
                    SetFault(CaptureReasonCode.TargetUnresponsive);
                }
                return;
            }

            var size = geometry.ClientScreenRect.Size;
            if (buffer is not null && buffer.Size != size)
            {
                buffer.Dispose();
                buffer = null;
            }
            buffer ??= new DIBSurface(Window, size);
            var captured = GetCaptureTime();
            lock (Gate)
            {
                if (IsStopped || ExpireRequest(started))
                {
                    return;
                }
            }
            buffer.CaptureClient(Window);

            lock (Gate)
            {
                if (!IsStopped && !ExpireRequest(started) && TryObserveGeometry(out var current) && current == geometry &&
                    generation == CurrentGeneration && GetWritableSlot() is { } slot)
                {
                    (slot.Surface, buffer) = (buffer, (DIBSurface?)slot.Surface);
                    Publish(slot, geometry, captured);
                }
            }
        }
        catch (Exception ex)
        {
            lock (Gate)
            {
                SetFault(CaptureReasonCode.FrameProcessingFailed, ex);
            }
        }
        finally
        {
            lock (Gate)
            {
                _requestStarted = null;
            }

            buffer?.Dispose();
        }
    }

    private bool ExpireRequest(long started)
    {
        if (Clock.GetElapsedTime(started) < RequestTimeout)
        {
            return false;
        }
        SetFault(CaptureReasonCode.PrintWindowRequestTimeout, timeout: RequestTimeout);
        return true;
    }

    protected override byte[] ReadPixels(FrameSlot slot, Rectangle roi, Size readbackSize) =>
        ((DIBSurface)slot.Surface!).ReadPixels(roi);

    // The base class owns all published surfaces. Late workers dispose their own DIB.
    protected override void DisposeResources() { }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint window);

    internal sealed class DIBSurface : IDisposable
    {
        private const uint ClientOnly = 0x0001;
        private const uint RenderFullContent = 0x0002;
        private readonly int _stride;
        private readonly int _length;
        private int _disposed;
        private nint _dc;
        private nint _bitmap;
        private nint _previousBitmap;
        private nint _bits;

        public DIBSurface(nint window, Size size)
        {
            Size = size;
            _stride = checked(size.Width * CaptureFrame.BytesPerPixel);
            _length = checked(_stride * size.Height);

            try
            {
                nint windowDc = GetDC(window);
                if (windowDc == 0)
                {
                    throw NativeError("GetDC");
                }
                try
                {
                    _dc = CreateCompatibleDC(windowDc);
                    if (_dc == 0)
                    {
                        throw NativeError("CreateCompatibleDC");
                    }
                }
                finally
                {
                    ReleaseDC(window, windowDc);
                }

                var info = new BitmapInfo
                {
                    Header = new BitmapInfoHeader
                    {
                        Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                        Width = size.Width,
                        Height = -size.Height,
                        Planes = 1,
                        BitsPerPixel = 32
                    }
                };
                _bitmap = CreateDIBSection(_dc, ref info, 0, out _bits, 0, 0);
                if (_bitmap == 0 || _bits == 0)
                {
                    throw NativeError("CreateDIBSection");
                }

                _previousBitmap = SelectObject(_dc, _bitmap);
                if (_previousBitmap is 0 or -1)
                {
                    throw NativeError("SelectObject");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public Size Size { get; }

        public unsafe void CaptureClient(nint window)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var buffer = new Span<byte>((void*)_bits, _length);
            buffer.Clear();
            if (!PrintWindow(window, _dc, ClientOnly | RenderFullContent))
            {
                GdiFlush();
                buffer.Clear();
                if (!PrintWindow(window, _dc, ClientOnly))
                {
                    throw NativeError("PrintWindow");
                }
            }
            if (!GdiFlush())
            {
                throw NativeError("GdiFlush");
            }
        }

        public byte[] ReadPixels(Rectangle roi)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            int bytesPerRow = checked(roi.Width * CaptureFrame.BytesPerPixel);
            var result = new byte[checked(bytesPerRow * roi.Height)];
            nint rowStart = _bits + roi.Y * _stride + roi.X * CaptureFrame.BytesPerPixel;
            for (int row = 0; row < roi.Height; row++)
            {
                Marshal.Copy(rowStart + row * _stride, result, row * bytesPerRow, bytesPerRow);
            }
            for (int alpha = 3; alpha < result.Length; alpha += CaptureFrame.BytesPerPixel)
            {
                result[alpha] = 255;
            }
            return result;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            // DeleteObject fails for selected bitmaps. Destroy the private DC first,
            // even when restoring the original selection fails during cleanup.
            if (_previousBitmap is not (0 or -1))
                SelectObject(_dc, _previousBitmap);
            if (_dc != 0 && !DeleteDC(_dc))
                Trace.TraceWarning("PrintWindow.DeleteDCFailed");
            if (_bitmap != 0 && !DeleteObject(_bitmap))
                Trace.TraceWarning("PrintWindow.DeleteObjectFailed");
            _bitmap = _bits = _dc = 0;
        }

        private static Win32Exception NativeError(string operation)
        {
            int error = Marshal.GetLastPInvokeError();
            return new Win32Exception(error, $"{operation} failed (Win32 error {error}).");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public BitmapInfoHeader Header;
            public uint Color;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public uint Size;
            public int Width;
            public int Height;
            public ushort Planes;
            public ushort BitsPerPixel;
            public uint Compression;
            public uint ImageSize;
            public int XPixelsPerMeter;
            public int YPixelsPerMeter;
            public uint ColorsUsed;
            public uint ImportantColors;
        }

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern nint GetDC(nint window);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int ReleaseDC(nint window, nint dc);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PrintWindow(nint window, nint dc, uint flags);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern nint CreateCompatibleDC(nint dc);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits,
            nint section, uint offset);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern nint SelectObject(nint dc, nint item);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(nint item);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteDC(nint dc);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GdiFlush();
    }
}
