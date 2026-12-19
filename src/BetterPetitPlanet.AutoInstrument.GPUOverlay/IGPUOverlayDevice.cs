using Vortice.Direct2D1;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

internal interface IGPUOverlayDevice : IDisposable
{
    ID2D1DeviceContext Context { get; }
    nint FrameLatencyHandle { get; }
    int GetDeviceRemovedReason();
    void Resize(int width, int height, float dotsPerInch);
    void Begin();
    void End();
    void Present();
}
