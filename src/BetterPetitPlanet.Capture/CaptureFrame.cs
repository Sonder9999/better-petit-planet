using System.Drawing;

namespace BetterPetitPlanet.Capture;

public readonly record struct CaptureFrameInfo(long FrameSeq, long Generation, long CapturedTimestamp,
    nint WindowHandle, uint ProcessId, Rectangle ClientScreenRect, double DPIScale, CaptureBackendKind Backend,
    DateTimeOffset CapturedAtUtc);

/// <summary>A retained snapshot of tightly packed BGRA8 pixels in top-down row order.</summary>
public sealed class CaptureFrame
{
    internal const int BytesPerPixel = 4;
    private readonly byte[] _pixels;
    internal CaptureFrame(CaptureFrameInfo info, Rectangle sourceROI, Size size, byte[] pixels)
    {
        Info = info;
        SourceROI = sourceROI;
        Width = size.Width;
        Height = size.Height;
        _pixels = pixels;
    }

    public CaptureFrameInfo Info { get; }
    public long FrameSeq => Info.FrameSeq;
    public long Generation => Info.Generation;
    public long CapturedTimestamp => Info.CapturedTimestamp;
    public Rectangle ClientScreenRect => Info.ClientScreenRect;
    public double DPIScale => Info.DPIScale;
    public DateTimeOffset CapturedAtUtc => Info.CapturedAtUtc;

    /// <summary>Client-relative source bounds before preview scaling.</summary>
    public Rectangle SourceROI { get; }

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * BytesPerPixel;
    public ReadOnlySpan<byte> BGRAPixels => _pixels;

    internal CaptureFrame ScaleTo(Size size)
    {
        if (size.Width == Width && size.Height == Height)
        {
            return this;
        }

        int stride = checked(size.Width * BytesPerPixel);
        var pixels = new byte[checked(stride * size.Height)];
        for (int y = 0; y < size.Height; y++)
        {
            int sourceRow = (int)((long)y * Height / size.Height) * Stride;
            for (int x = 0; x < size.Width; x++)
            {
                int sourceColumn = (int)((long)x * Width / size.Width) * BytesPerPixel;
                _pixels.AsSpan(sourceRow + sourceColumn, BytesPerPixel)
                    .CopyTo(pixels.AsSpan(y * stride + x * BytesPerPixel, BytesPerPixel));
            }
        }

        return new CaptureFrame(Info, SourceROI, size, pixels);
    }
}
