using System.Drawing;
using BetterPetitPlanet.Core.Geometry;

namespace BetterPetitPlanet.Capture;

/// <summary>Pins one publication. Reads return null once it has expired or its generation has been fenced.</summary>
public abstract class CaptureFrameRef : IDisposable
{
    public abstract CaptureFrameInfo Info { get; }
    public abstract CaptureFrameRef Retain();
    public abstract CaptureFrame? CaptureROI(Rectangle clientROI);
    public abstract CaptureFrame? CaptureROI(Rectangle clientROI, Size outputSize);
    public abstract void Dispose();

    public CaptureFrame? CaptureROI(NormalizedRect clientROI) => CaptureROI(clientROI.ToPixels(Info.ClientScreenRect.Size));

    public CaptureFrame? CaptureROI(AnchoredRect clientROI) =>
        CaptureROI(CoordinateMapper.ToClientPixels(clientROI, Info.ClientScreenRect.Size));

    public CaptureFrame? CaptureFullFrame() => CaptureROI(new Rectangle(Point.Empty, Info.ClientScreenRect.Size));

    public CaptureFrame? CapturePreview(int maxWidth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWidth);
        var client = Info.ClientScreenRect.Size;
        if (client.Width <= 0 || client.Height <= 0)
            return null;

        int width = Math.Min(maxWidth, client.Width);
        int height = Math.Max(1, (int)Math.Round((double)client.Height * width / client.Width));
        return CaptureROI(new Rectangle(Point.Empty, client), new Size(width, height));
    }
}

internal sealed class PinnedCaptureFrame : CaptureFrameRef
{
    private readonly object _lifetime = new();
    private readonly CaptureBackend _backend;
    private readonly CaptureBackend.FrameSlot _slot;
    private volatile bool _disposed;

    internal PinnedCaptureFrame(CaptureBackend backend, CaptureBackend.FrameSlot slot)
    {
        _backend = backend;
        _slot = slot;
        Info = slot.Info;
        slot.AddPin();
    }

    public override CaptureFrameInfo Info { get; }

    public override CaptureFrameRef Retain()
    {
        // A live handle keeps the slot pinned without entering the readback lock.
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new PinnedCaptureFrame(_backend, _slot);
        }
    }

    public override CaptureFrame? CaptureROI(Rectangle clientROI) => ReadROI(clientROI, null);

    public override CaptureFrame? CaptureROI(Rectangle clientROI, Size outputSize) =>
        outputSize.Width > 0 && outputSize.Height > 0 ? ReadROI(clientROI, outputSize) : null;

    private CaptureFrame? ReadROI(Rectangle clientROI, Size? outputSize)
    {
        var roi = NormalizedRect.ClipPixels(clientROI, Info.ClientScreenRect.Size);
        Lazy<CaptureFrame> preview;
        lock (_backend.Gate)
        {
            if (_disposed)
                return null;
            if (outputSize is not { } size)
                return _backend.Read(_slot, roi, null);
            if (!_backend.CanRead(_slot))
                return null;

            var key = (roi, size);
            if (!_slot.ScaledReadbacks.TryGetValue(key, out preview!))
            {
                if (_backend.Read(_slot, roi, size) is not { } frame)
                    return null;
                preview = new(() => frame.ScaleTo(size));
                _slot.ScaledReadbacks.Add(key, preview);
            }
        }

        // CPU backends scale once per request without holding the publication lock.
        var scaled = preview.Value;
        lock (_backend.Gate)
        {
            return !_disposed && _backend.CanRead(_slot) ? scaled : null;
        }
    }

    public override void Dispose()
    {
        lock (_lifetime)
        {
            if (!_disposed)
            {
                _disposed = true;
                _slot.RemovePin();
            }
        }
    }
}
