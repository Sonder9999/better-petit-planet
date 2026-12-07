using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Beta;
using OpenCvSharp;
using OpenCvSharp.Extensions;

namespace BetterPetitPlanet.GameTask.Common;

public readonly record struct ClientWindowRect(int Left, int Top, int Width, int Height);

/// <summary>
/// Shared read-only frame capture, WPF preview conversion, and annotated snapshot helper
/// used by VisionLab, BugCatching, Beachcombing, and other automation services.
/// </summary>
public static class AutomationFrameHelper
{
    public const int VkF12 = 0x7B;

    public static bool IsF12Pressed() => (GetAsyncKeyState(VkF12) & 0x8000) != 0;

    public static ClientWindowRect ReadClientRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var rc))
            return default;
        var pt = new NativePoint { X = 0, Y = 0 };
        if (!ClientToScreen(hwnd, ref pt))
            return default;
        return new ClientWindowRect(pt.X, pt.Y, rc.Right - rc.Left, rc.Bottom - rc.Top);
    }

    public static Mat? CaptureClientFrame(IntPtr hwnd, out ClientWindowRect clientRect)
    {
        clientRect = ReadClientRect(hwnd);
        if (clientRect.Width <= 0 || clientRect.Height <= 0)
            return null;

        using var bmp = new Bitmap(clientRect.Width, clientRect.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(
                clientRect.Left,
                clientRect.Top,
                0,
                0,
                new System.Drawing.Size(clientRect.Width, clientRect.Height),
                CopyPixelOperation.SourceCopy);
        }
        return BitmapConverter.ToMat(bmp);
    }

    public static BitmapSource? ToPreviewBitmapSource(Mat bgr, int maxWidth = 960)
    {
        if (bgr is null || bgr.Empty())
            return null;

        Mat source = bgr;
        Mat? resized = null;
        try
        {
            if (bgr.Width > maxWidth)
            {
                double ratio = maxWidth / (double)bgr.Width;
                int targetH = Math.Max(1, (int)Math.Round(bgr.Height * ratio));
                resized = new Mat();
                Cv2.Resize(bgr, resized, new OpenCvSharp.Size(maxWidth, targetH), 0, 0, InterpolationFlags.Area);
                source = resized;
            }

            var bs = BitmapSource.Create(
                source.Width,
                source.Height,
                96,
                96,
                PixelFormats.Bgr24,
                null,
                source.Data,
                (int)(source.Step() * source.Height),
                (int)source.Step());
            bs.Freeze();
            return bs;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    /// <summary>
    /// Saves raw frame and an annotated copy with overlay boxes into data/snapshots for review.
    /// </summary>
    public static (string RawPath, string AnnotatedPath) SaveReviewSnapshot(
        Mat bgr,
        string prefix,
        IReadOnlyList<VisionOverlayBox> boxes,
        string? statusLine = null)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "data", "snapshots");
        Directory.CreateDirectory(dir);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        string rawPath = Path.Combine(dir, $"{prefix}_{stamp}_raw.png");
        string annotatedPath = Path.Combine(dir, $"{prefix}_{stamp}_overlay.png");

        Cv2.ImEncode(".png", bgr, out byte[] rawBytes);
        File.WriteAllBytes(rawPath, rawBytes);

        using Mat annotated = bgr.Clone();
        foreach (var box in boxes)
        {
            int x = Math.Clamp((int)Math.Round(box.LeftPercent * annotated.Width), 0, annotated.Width - 1);
            int y = Math.Clamp((int)Math.Round(box.TopPercent * annotated.Height), 0, annotated.Height - 1);
            int w = Math.Clamp((int)Math.Round(box.WidthPercent * annotated.Width), 1, annotated.Width - x);
            int h = Math.Clamp((int)Math.Round(box.HeightPercent * annotated.Height), 1, annotated.Height - y);

            Scalar color = ParseHexBgr(box.ColorHex);
            Cv2.Rectangle(annotated, new Rect(x, y, w, h), color, box.IsDashed ? 2 : 3);
            if (!string.IsNullOrWhiteSpace(box.Label))
            {
                int textY = Math.Max(22, y - 6);
                Cv2.PutText(annotated, box.Label, new OpenCvSharp.Point(x, textY),
                    HersheyFonts.HersheySimplex, 0.55, Scalar.Black, 3, LineTypes.AntiAlias);
                Cv2.PutText(annotated, box.Label, new OpenCvSharp.Point(x, textY),
                    HersheyFonts.HersheySimplex, 0.55, color, 1, LineTypes.AntiAlias);
            }
        }

        if (!string.IsNullOrWhiteSpace(statusLine))
        {
            Cv2.Rectangle(annotated, new Rect(0, 0, annotated.Width, 32), new Scalar(18, 22, 28), -1);
            Cv2.PutText(annotated, statusLine, new OpenCvSharp.Point(10, 22),
                HersheyFonts.HersheySimplex, 0.58, new Scalar(240, 244, 248), 1, LineTypes.AntiAlias);
        }

        Cv2.ImEncode(".png", annotated, out byte[] annBytes);
        File.WriteAllBytes(annotatedPath, annBytes);
        return (rawPath, annotatedPath);
    }

    public static void SetCursorNormalized(ClientWindowRect clientRect, double normX, double normY)
    {
        int sx = clientRect.Left + (int)Math.Round(Math.Clamp(normX, 0.0, 1.0) * clientRect.Width);
        int sy = clientRect.Top + (int)Math.Round(Math.Clamp(normY, 0.0, 1.0) * clientRect.Height);
        SetCursorPos(sx, sy);
    }

    private static Scalar ParseHexBgr(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && hex.StartsWith('#') && hex.Length == 7)
            {
                int r = Convert.ToInt32(hex.Substring(1, 2), 16);
                int g = Convert.ToInt32(hex.Substring(3, 2), 16);
                int b = Convert.ToInt32(hex.Substring(5, 2), 16);
                return new Scalar(b, g, r);
            }
        }
        catch { /* fallback */ }
        return new Scalar(80, 220, 255);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
}
