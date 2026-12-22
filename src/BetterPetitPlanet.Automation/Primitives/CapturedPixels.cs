using BetterPetitPlanet.Capture;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Primitives;

internal static class CapturedPixels
{
    public static unsafe Mat ToBGR(CaptureFrame frame)
    {
        var bgr = new Mat();
        try
        {
            fixed (byte* pixels = frame.BGRAPixels)
            {
                using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels, frame.Stride);
                Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
            }
            return bgr;
        }
        catch
        {
            bgr.Dispose();
            throw;
        }
    }
}
