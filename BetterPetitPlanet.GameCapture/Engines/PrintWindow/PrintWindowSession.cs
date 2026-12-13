using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameCapture.Engines.PrintWindow;

public readonly record struct PrintWindowDiagnostics(
    bool LastFrameWasBlack,
    bool UsedBitBltFallback,
    bool UsePureBitBlt,
    bool AutoFixWin11BitBltApplied,
    string? DiagnosticHint);

public readonly record struct PrintWindowFallbackOutcome(
    bool Succeeded,
    bool IsAllBlack,
    bool UsedBitBltFallback,
    string? DiagnosticHint);

public class PrintWindowSession : IDisposable
{
    public const string BlackFrameDiagnosticHint = "PrintWindow 捕获全黑，建议切换 WGC 或启用 Win11 兼容修复并重启游戏";

    public const int MaxPooledBuffers = 4;

    private readonly HWND _hWnd;
    private readonly object _lockObject = new();
    private readonly bool _usePureBitBlt;

    private Gdi32.SafeHBITMAP _hBitmap;
    private IntPtr _bitsPtr;
    private readonly int _stride;
    private Gdi32.SafeHDC _hdcDest;
    private User32.SafeReleaseHDC _hdcSrc;
    private HGDIOBJ _oldBitmap;
    private readonly int _bufferSize;
    private readonly ConcurrentStack<IntPtr> _bufferPool = [];
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public bool UsePureBitBlt => _usePureBitBlt;
    public bool LastFrameWasBlack { get; private set; }
    public bool UsedBitBltFallback { get; private set; }
    public string? LastDiagnosticHint { get; private set; }
    public int PooledBufferCount => _bufferPool.Count;
    public bool IsDisposed
    {
        get
        {
            lock (_lockObject)
            {
                return _disposed;
            }
        }
    }

    public bool Invalid => _disposed || _hWnd.IsNull || _hdcSrc.IsInvalid || _hdcDest.IsInvalid || _hBitmap.IsInvalid || _bitsPtr == 0;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(HWND hwnd, HDC hdcBlt, uint nFlags);

    private const uint PW_CLIENTONLY = 0x00000001;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    public PrintWindowSession(HWND hWnd, int w, int h, bool usePureBitBlt = false)
    {
        if (hWnd.IsNull) throw new ArgumentException("hWnd is invalid", nameof(hWnd));
        if (w <= 0 || h <= 0) throw new ArgumentException("Invalid width or height", nameof(w));

        _hWnd = hWnd;
        Width = w;
        Height = h;
        _usePureBitBlt = usePureBitBlt;

        lock (_lockObject)
        {
            try
            {
                _hdcSrc = User32.GetDC(_hWnd);
                _hdcDest = Gdi32.CreateCompatibleDC(_hdcSrc.IsInvalid ? IntPtr.Zero : _hdcSrc);
                if (_hdcDest.IsInvalid)
                {
                    Debug.Fail("Failed to create CompatibleDC");
                    throw new InvalidOperationException($"Failed to create CompatibleDC for {_hWnd}");
                }

                var bmi = new Gdi32.BITMAPINFO
                {
                    bmiHeader = new Gdi32.BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<Gdi32.BITMAPINFOHEADER>(),
                        biWidth = Width,
                        biHeight = -Height, // Top-down image
                        biPlanes = 1,
                        biBitCount = 24,
                        biCompression = Gdi32.BitmapCompressionMode.BI_RGB,
                        biSizeImage = 0
                    }
                };
                _hBitmap = Gdi32.CreateDIBSection(_hdcDest, bmi, Gdi32.DIBColorMode.DIB_RGB_COLORS, out _bitsPtr, IntPtr.Zero);

                if (_hBitmap.IsInvalid || _bitsPtr == 0)
                {
                    if (!_hBitmap.IsInvalid) Gdi32.DeleteObject(_hBitmap);
                    _hdcDest.Dispose();
                    _hdcSrc.Dispose();
                    Debug.Fail("Failed to create DIBSection");
                    throw new InvalidOperationException($"Failed to create DIBSection for {_hWnd}");
                }

                _stride = (Width * 3 + 3) & ~3;
                _bufferSize = _stride * Height;
                _oldBitmap = Gdi32.SelectObject(_hdcDest, _hBitmap);
            }
            catch
            {
                ReleaseResources();
                throw;
            }
            finally
            {
                Gdi32.GdiFlush();
            }
        }
    }

    public void Dispose()
    {
        lock (_lockObject)
        {
            ReleaseResources();
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 快速检测 BGR/BGRA/灰度 Mat 是否为全黑帧：先进行 4x4 (16 点) 网格采样，
    /// 若 16 点全黑再通过 CountNonZero 做精确验证。
    /// </summary>
    public static bool IsFrameAllBlack(Mat? frame)
    {
        if (frame == null || frame.Empty())
        {
            return true;
        }

        int width = frame.Width;
        int height = frame.Height;
        int channels = frame.Channels();

        if (frame.Depth() == MatType.CV_8U && (channels == 3 || channels == 4 || channels == 1))
        {
            unsafe
            {
                byte* basePtr = (byte*)frame.Data.ToPointer();
                long step = frame.Step();
                if (basePtr != null && step > 0)
                {
                    for (int gy = 0; gy < 4; gy++)
                    {
                        int y = Math.Clamp((gy * height) / 4 + height / 8, 0, height - 1);
                        byte* row = basePtr + y * step;
                        for (int gx = 0; gx < 4; gx++)
                        {
                            int x = Math.Clamp((gx * width) / 4 + width / 8, 0, width - 1);
                            int offset = x * channels;
                            if (channels == 1)
                            {
                                if (row[offset] != 0) return false;
                            }
                            else
                            {
                                if ((row[offset] | row[offset + 1] | row[offset + 2]) != 0) return false;
                            }
                        }
                    }
                }
            }
        }

        if (channels == 1)
        {
            return Cv2.CountNonZero(frame) == 0;
        }

        if (channels == 4)
        {
            using var bgr = new Mat();
            Cv2.CvtColor(frame, bgr, ColorConversionCodes.BGRA2BGR);
            using var flatBgr = bgr.Reshape(1);
            return Cv2.CountNonZero(flatBgr) == 0;
        }

        using var flat = frame.Reshape(1);
        return Cv2.CountNonZero(flat) == 0;
    }

    /// <summary>
    /// 快速检测 24bpp BGR DIB 缓冲区是否为全黑：先做 4x4 (16 点) 网格采样，
    /// 仅在 16 点全黑时再逐行扫描有效像素字节（跳过行末对齐填充）。
    /// </summary>
    public static unsafe bool IsBufferAllBlack(IntPtr bitsPtr, int width, int height, int stride)
    {
        if (bitsPtr == IntPtr.Zero || width <= 0 || height <= 0 || stride < width * 3)
        {
            return true;
        }

        byte* basePtr = (byte*)bitsPtr.ToPointer();
        for (int gy = 0; gy < 4; gy++)
        {
            int y = Math.Clamp((gy * height) / 4 + height / 8, 0, height - 1);
            byte* row = basePtr + (long)y * stride;
            for (int gx = 0; gx < 4; gx++)
            {
                int x = Math.Clamp((gx * width) / 4 + width / 8, 0, width - 1);
                int offset = x * 3;
                if ((row[offset] | row[offset + 1] | row[offset + 2]) != 0)
                {
                    return false;
                }
            }
        }

        int rowBytes = width * 3;
        int longCount = rowBytes / 8;
        int tailStart = longCount * 8;
        for (int y = 0; y < height; y++)
        {
            byte* row = basePtr + (long)y * stride;
            long* row64 = (long*)row;
            for (int i = 0; i < longCount; i++)
            {
                if (row64[i] != 0)
                {
                    return false;
                }
            }

            for (int i = tailStart; i < rowBytes; i++)
            {
                if (row[i] != 0)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// 执行 PrintWindow -> BitBlt 的黑屏检测与自动回退决策链（纯逻辑入口，便于单测验证）。
    /// </summary>
    public static PrintWindowFallbackOutcome ExecuteCaptureFallbackChain(
        bool usePureBitBlt,
        Func<uint, bool> tryPrintWindow,
        Func<bool> tryBitBlt,
        Func<bool> isCurrentBufferBlack)
    {
        bool anyApiSucceeded = false;

        if (!usePureBitBlt)
        {
            uint[] flagOrder =
            [
                PW_CLIENTONLY | PW_RENDERFULLCONTENT,
                PW_RENDERFULLCONTENT,
                PW_CLIENTONLY
            ];

            foreach (uint flags in flagOrder)
            {
                if (!tryPrintWindow(flags))
                {
                    continue;
                }

                anyApiSucceeded = true;
                if (!isCurrentBufferBlack())
                {
                    return new PrintWindowFallbackOutcome(
                        Succeeded: true,
                        IsAllBlack: false,
                        UsedBitBltFallback: false,
                        DiagnosticHint: null);
                }
            }
        }

        if (tryBitBlt())
        {
            bool bitBltBlack = isCurrentBufferBlack();
            return new PrintWindowFallbackOutcome(
                Succeeded: true,
                IsAllBlack: bitBltBlack,
                UsedBitBltFallback: true,
                DiagnosticHint: bitBltBlack ? BlackFrameDiagnosticHint : null);
        }

        if (anyApiSucceeded)
        {
            return new PrintWindowFallbackOutcome(
                Succeeded: true,
                IsAllBlack: true,
                UsedBitBltFallback: false,
                DiagnosticHint: BlackFrameDiagnosticHint);
        }

        return new PrintWindowFallbackOutcome(
            Succeeded: false,
            IsAllBlack: true,
            UsedBitBltFallback: usePureBitBlt,
            DiagnosticHint: BlackFrameDiagnosticHint);
    }

    public unsafe Mat? GetImage()
    {
        lock (_lockObject)
        {
            if (_disposed || User32.IsIconic(_hWnd)) return null;

            bool TryPrintWindowWithFlush(uint flags) =>
                PrintWindow(_hWnd, _hdcDest, flags) && Gdi32.GdiFlush();

            bool TryBitBltWithFlush()
            {
                using var currentDc = User32.GetDC(_hWnd);
                if (currentDc.IsInvalid)
                {
                    return false;
                }

                return Gdi32.BitBlt(_hdcDest, 0, 0, Width, Height,
                    currentDc, 0, 0, Gdi32.RasterOperationMode.SRCCOPY) && Gdi32.GdiFlush();
            }

            var outcome = ExecuteCaptureFallbackChain(
                _usePureBitBlt,
                TryPrintWindowWithFlush,
                TryBitBltWithFlush,
                () => IsBufferAllBlack(_bitsPtr, Width, Height, _stride));

            LastFrameWasBlack = outcome.IsAllBlack;
            UsedBitBltFallback = outcome.UsedBitBltFallback;
            LastDiagnosticHint = outcome.DiagnosticHint;

            if (!outcome.Succeeded) return null;

            var buffer = AcquireBuffer();
            var src = (byte*)_bitsPtr.ToPointer();
            var dest = (byte*)buffer.ToPointer();
            var size = _bufferSize;
            var longSize = size / 8;
            var remaining = size % 8;

            var src64 = (long*)src;
            var dest64 = (long*)dest;
            for (var i = 0; i < longSize; i++)
            {
                dest64[i] = src64[i];
            }

            var src8 = (byte*)(src64 + longSize);
            var dest8 = (byte*)(dest64 + longSize);
            for (var i = 0; i < remaining; i++)
            {
                dest8[i] = src8[i];
            }

            var step = (long)_stride;
            return PrintWindowMat.FromPixelData(this, Height, Width, MatType.CV_8UC3, buffer, step);
        }
    }

    public IntPtr AcquireBuffer()
    {
        lock (_lockObject)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(PrintWindowSession));
            }

            return _bufferPool.TryPop(out var buffer) ? buffer : Marshal.AllocHGlobal(_bufferSize);
        }
    }

    public void ReleaseBuffer(IntPtr buffer)
    {
        if (buffer == IntPtr.Zero)
        {
            return;
        }

        bool shouldFree;
        lock (_lockObject)
        {
            shouldFree = _disposed || _bufferPool.Count >= MaxPooledBuffers;
            if (!shouldFree)
            {
                _bufferPool.Push(buffer);
            }
        }

        if (shouldFree)
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void ReleaseResources()
    {
        _disposed = true;

        if (_bitsPtr != 0)
        {
            _bitsPtr = 0;
        }

        if (!_hdcDest.IsInvalid && !_oldBitmap.IsNull)
        {
            Gdi32.SelectObject(_hdcDest, _oldBitmap);
            _oldBitmap = default;
        }

        if (!_hBitmap.IsInvalid)
        {
            _hBitmap.Dispose();
        }

        if (!_hdcDest.IsInvalid)
        {
            _hdcDest.Dispose();
        }

        if (!_hdcSrc.IsInvalid)
        {
            _hdcSrc.Dispose();
        }

        while (_bufferPool.TryPop(out var buffer))
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
