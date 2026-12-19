using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BetterPetitPlanet.AutoInstrument.GPUOverlay;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Skins;

namespace BetterPetitPlanet.App.Controls;

public sealed class GPUInstrumentPreviewHost : HwndHost
{
    private GPUInstrumentPreview? _preview;

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        _preview = new GPUInstrumentPreview(parent.Handle);
        return new HandleRef(this, _preview.Handle);
    }

    protected override void DestroyWindowCore(HandleRef window)
    {
        _preview?.Dispose();
        _preview = null;
    }

    internal void ReleaseResources() => _preview?.ReleaseResources();

    internal bool TryRender(InstrumentPreviewSource source, InstrumentRenderStyle style, InstrumentSkin skin)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return _preview?.TryRender((int)Math.Round(ActualWidth * dpi.DpiScaleX),
            (int)Math.Round(ActualHeight * dpi.DpiScaleY), (float)dpi.PixelsPerInchX, source, style, skin) == true;
    }
}
