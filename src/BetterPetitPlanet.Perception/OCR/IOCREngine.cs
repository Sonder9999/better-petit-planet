using System.Drawing;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.Perception;

public interface IOCREngine
{
    // Implementations without a model can accept work immediately.
    bool Prepare(string locale, int deviceId) => true;

    /// <summary>Recognizes one line. Bounds are relative to the pixel buffer; null means unavailable.</summary>
    string? Recognize(CaptureFrame image, string locale, int deviceId, Rectangle? pixelBounds = null);
}
