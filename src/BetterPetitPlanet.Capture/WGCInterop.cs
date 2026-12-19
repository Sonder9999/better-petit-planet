using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ApiInformation = Windows.Foundation.Metadata.ApiInformation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace BetterPetitPlanet.Capture;

internal static class WGCInterop
{
    public static void ConfigureSession(GraphicsCaptureSession session)
    {
        TryDisable(nameof(GraphicsCaptureSession.IsCursorCaptureEnabled), () => session.IsCursorCaptureEnabled = false);
        TryDisable(nameof(GraphicsCaptureSession.IsBorderRequired), () => session.IsBorderRequired = false);
    }

    internal static void TryDisable(string property, Action disable)
    {
        if (!ApiInformation.IsWriteablePropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", property))
            return;
        try
        {
            disable();
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or NotSupportedException)
        {
            // Borderless capture may be denied even when the property exists.
            Trace.TraceWarning("WGC {0} unavailable ({1:X8}).", property, error.HResult);
        }
    }

    internal static (ID3D11Device Device, ID3D11DeviceContext Context) CreateDevice()
    {
        try
        {
            return CreateDevice(DriverType.Hardware);
        }
        catch (SharpGen.Runtime.SharpGenException error)
        {
            Trace.TraceWarning("WGC hardware device unavailable, trying WARP: {0}", error);
            return CreateDevice(DriverType.Warp);
        }
    }

    internal static (ID3D11Device Device, ID3D11DeviceContext Context) CreateDevice(DriverType driver)
    {
        D3D11.D3D11CreateDevice(null, driver, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out var device, out ID3D11DeviceContext context).CheckError();
        try
        {
            using var multithread = context.QueryInterfaceOrNull<ID3D11Multithread>();
            multithread?.SetMultithreadProtected(true);
            device.DeviceRemovedReason.CheckError();
            return (device, context);
        }
        catch
        {
            context.Dispose();
            device.Dispose();
            throw;
        }
    }

    public static GraphicsCaptureItem CreateItem(nint window)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        Marshal.ThrowExceptionForHR(interop.CreateForWindow(window, ref itemId, out nint item));
        try
        {
            return GraphicsCaptureItem.FromAbi(item);
        }
        finally
        {
            Marshal.Release(item);
        }
    }

    public static IDirect3DDevice WrapDevice(ID3D11Device device)
    {
        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out nint winrtDevice));
        try
        {
            return MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevice);
        }
        finally
        {
            Marshal.Release(winrtDevice);
        }
    }

    public static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var interop = surface.As<IDirect3DDXGIInterfaceAccess>();
        var textureId = typeof(ID3D11Texture2D).GUID;
        Marshal.ThrowExceptionForHR(interop.GetInterface(ref textureId, out nint texture));
        return new ID3D11Texture2D(texture);
    }

    public static bool TryGetExtendedFrameBounds(nint window, out Rectangle bounds)
    {
        const uint ExtendedFrameBounds = 9;
        int result = DwmGetWindowAttribute(window, ExtendedFrameBounds, out var rect, Marshal.SizeOf<NativeRect>());
        bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return result >= 0 && bounds.Width > 0 && bounds.Height > 0;
    }

    internal static bool TryCalculateCrop(Rectangle client, Rectangle frame, Size contentSize, out Rectangle crop)
    {
        crop = Rectangle.Empty;
        if (client.Width <= 0 || client.Height <= 0 || frame.Size != contentSize || !frame.Contains(client))
        {
            return false;
        }

        crop = new Rectangle(client.X - frame.X, client.Y - frame.Y, client.Width, client.Height);
        return true;
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, ref Guid interfaceId, out nint result);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDXGIInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(ref Guid interfaceId, out nint result);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out NativeRect rect, int size);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint device);
}
