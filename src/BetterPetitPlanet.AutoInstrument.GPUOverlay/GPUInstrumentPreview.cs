using System.Diagnostics;
using System.Runtime.InteropServices;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Skins;
using Vortice.Mathematics;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

/// <summary>Single-threaded DirectComposition surface for an embedded preview, independent of the game overlay.</summary>
public sealed class GPUInstrumentPreview : IDisposable
{
    private const uint Child = 0x40000000, Disabled = 0x08000000;
    private CompositionDevice? _device;
    private GPUInstrumentDrawing? _drawing;
    private long? _blockedSince;

    public GPUInstrumentPreview(nint parent)
    {
        ArgumentOutOfRangeException.ThrowIfZero(parent);
        Handle = NativeWindow.CreateWindowEx(0, "STATIC", string.Empty, Child | Disabled, 0, 0, 1, 1,
            parent, 0, NativeWindow.GetModuleHandle(null), 0);
        NativeWindow.Check(Handle != 0);
    }

    public nint Handle { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    public bool TryRender(int width, int height, float dpi, InstrumentPreviewSource source,
        InstrumentRenderStyle style, InstrumentSkin skin)
    {
        ObjectDisposedException.ThrowIf(Handle == 0, this);
        if (width <= 0 || height <= 0 || !float.IsFinite(dpi) || dpi <= 0)
            return false;

        _device ??= new CompositionDevice(Handle, width, height, dpi);
        // Skip a busy swap chain instead of waiting for v-sync on the dispatcher.
        uint status = WaitForSingleObject(_device.FrameLatencyHandle, 0);
        if (status == 258) // WAIT_TIMEOUT
        {
            _blockedSince ??= Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_blockedSince.Value) > TimeSpan.FromSeconds(1))
                throw new TimeoutException("AutoInstrument.Preview.FrameLatency");
            return false;
        }
        NativeWindow.Check(status == 0);
        _blockedSince = null;
        _device.Resize(width, height, dpi);
        _drawing ??= new GPUInstrumentDrawing(_device.Context);
        var (snapshot, hits) = source.Capture(style, skin.HitEffectDurationMs);
        var frame = new GPUOverlayFrame(_device.Context, width * 96f / dpi, height * 96f / dpi, Stopwatch.GetTimestamp());
        _device.Begin();
        _device.Context.Clear(new Color4(.06f, .09f, .13f, 1));
        _drawing.Draw(frame, snapshot, skin, hits, TimeProvider.System);
        _device.End();
        _device.Present();
        return true;
    }

    public void ReleaseResources()
    {
        _drawing?.Dispose();
        _drawing = null;
        _device?.Dispose();
        _device = null;
        _blockedSince = null;
    }

    public void Dispose()
    {
        ReleaseResources();
        if (Handle == 0) return;
        NativeWindow.Check(NativeWindow.DestroyWindow(Handle));
        Handle = 0;
    }
}
