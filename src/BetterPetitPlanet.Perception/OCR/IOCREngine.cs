using System.Drawing;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.Perception;

public interface IOCREngine
{
    /// <summary>Recognizes one line. Bounds are relative to the pixel buffer; null means unavailable.</summary>
    string? Recognize(CaptureFrame image, string locale, int deviceId, Rectangle? pixelBounds = null);
}
