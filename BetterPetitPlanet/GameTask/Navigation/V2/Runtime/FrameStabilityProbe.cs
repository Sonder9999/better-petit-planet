using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public interface IFrameStabilityProbe
{
    Task WaitUntilStableAsync(CancellationToken ct);
}

internal sealed class FrameStabilityProbe(ICaptureFrameSource frames, NavigationConfig config) : IFrameStabilityProbe
{
    public async Task WaitUntilStableAsync(CancellationToken ct)
    {
        using var previous = new Mat();
        using var gray = new Mat();
        int stable = 0;
        bool havePrevious = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using (var frame = await frames.CaptureAsync(ct).ConfigureAwait(false))
            {
                if (frame is null || frame.Image.Empty())
                {
                    stable = 0;
                    havePrevious = false;
                }
                else
                {
                    if (frame.Image.Channels() == 1) frame.Image.CopyTo(gray);
                    else Cv2.CvtColor(frame.Image, gray, ColorConversionCodes.BGR2GRAY);
                    bool quiet = havePrevious && gray.Size() == previous.Size() &&
                        Cv2.Norm(gray, previous, NormTypes.L1) / gray.Total() < config.CameraStableMeanDifference;
                    stable = quiet ? stable + 1 : 0;
                    if (stable >= Math.Max(1, config.CameraStableFrames)) return;
                    gray.CopyTo(previous);
                    havePrevious = true;
                }
            }
            await Task.Delay(Math.Max(1, config.CameraSampleIntervalMs), ct).ConfigureAwait(false);
        }
    }
}
