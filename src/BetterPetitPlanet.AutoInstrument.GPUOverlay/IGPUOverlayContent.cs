using Vortice.Direct2D1;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

/// <summary>All callbacks run on the overlay's render thread.</summary>
internal interface IGPUOverlayContent : IDisposable
{
    void OnDeviceCreated(ID2D1DeviceContext context);
    void OnDeviceDestroyed();
    void Render(in GPUOverlayFrame frame);
    bool NeedsContinuousRender { get; }
}

internal readonly record struct GPUOverlayFrame(ID2D1DeviceContext Context, float WidthDIP, float HeightDIP,
    long MonotonicTimestamp);
