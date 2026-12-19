using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using static Vortice.Direct3D11.D3D11;

namespace BetterPetitPlanet.App.Controls;

public sealed partial class GPUVideoPlayerControl
{
    // D3D11 resources
    private ID3D11Device? _d3d11Device;
    private ID3D11DeviceContext? _d3d11Context;
    private ID3D11Texture2D? _d3d11Texture;
    private IDirect3DSurface? _winrtSurface;
    private int _surfaceWidth;
    private int _surfaceHeight;

    // D3D9Ex COM pointers (zero-copy shared surface into WPF D3DImage)
    private nint _d3d9Ex;
    private nint _d3d9DeviceEx;
    private nint _d3d9Texture;
    private nint _d3d9Surface;

    private void EnsureGPUDevices()
    {
        lock (_gpuLock)
        {
            if (_d3d11Device == null)
            {
                D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1],
                    out _d3d11Device,
                    out _d3d11Context).CheckError();

                // 启用 D3D11 多线程保护，确保解码回调线程与 UI 线程安全共享设备
                using var multithread = _d3d11Device.QueryInterfaceOrNull<ID3D11Multithread>();
                multithread?.SetMultithreadProtected(true);
            }

            if (_d3d9DeviceEx == 0)
            {
                CreateD3D9ExDevice();
            }
        }
    }

    private bool TryEnsureSharedSurfaceOnUIThread(int width, int height)
    {
        try
        {
            EnsureGPUDevices();

            nint newD3d9Surface;
            lock (_gpuLock)
            {
                if (_d3d11Texture != null && _surfaceWidth == width && _surfaceHeight == height && _d3d9Surface != 0)
                {
                    return true;
                }

                DisposeSurfacesLocked();

                var desc = new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.Shared
                };

                _d3d11Texture = _d3d11Device!.CreateTexture2D(desc);

                nint sharedHandle;
                using (var dxgiResource = _d3d11Texture.QueryInterface<IDXGIResource>())
                {
                    sharedHandle = dxgiResource.SharedHandle;
                }
                if (sharedHandle == 0)
                {
                    throw new InvalidOperationException("D3D11 texture did not return a valid DXGI shared handle.");
                }

                using (var dxgiSurface = _d3d11Texture.QueryInterface<IDXGISurface>())
                {
                    int hr = CreateDirect3D11SurfaceFromDXGISurface(dxgiSurface.NativePointer, out nint inspectablePtr);
                    Marshal.ThrowExceptionForHR(hr);
                    try
                    {
                        _winrtSurface = MarshalInterface<IDirect3DSurface>.FromAbi(inspectablePtr);
                    }
                    finally
                    {
                        Marshal.Release(inspectablePtr);
                    }
                }

                CreateD3D9SharedSurfaceLocked(width, height, sharedHandle);
                _surfaceWidth = width;
                _surfaceHeight = height;
                newD3d9Surface = _d3d9Surface;
            }

            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, newD3d9Surface, enableSoftwareFallback: true);
            }
            finally
            {
                _d3dImage.Unlock();
            }

            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("GPUVideoPlayerControl could not create a shared D3D11/D3D9Ex texture ({0}x{1}). Error={2}", width, height, ex.Message);
            return false;
        }
    }

    private void ClearBackBufferAndSurfaces()
    {
        if (Dispatcher.CheckAccess())
        {
            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }

        lock (_gpuLock)
        {
            DisposeSurfacesLocked();
        }
    }

    private void DisposeSurfacesLocked()
    {
        _surfaceWidth = 0;
        _surfaceHeight = 0;

        _winrtSurface?.Dispose();
        _winrtSurface = null;

        _d3d11Texture?.Dispose();
        _d3d11Texture = null;

        ReleaseCom(ref _d3d9Surface);
        ReleaseCom(ref _d3d9Texture);
    }

    #region D3D9Ex & WinRT Surface Interop

    private const uint D3D_SDK_VERSION = 32;
    private const uint D3DDEVTYPE_HAL = 1;
    private const uint D3DCREATE_FPU_PRESERVE = 0x00000002;
    private const uint D3DCREATE_MULTITHREADED = 0x00000004;
    private const uint D3DCREATE_HARDWARE_VERTEXPROCESSING = 0x00000040;
    private const uint D3DSWAPEFFECT_DISCARD = 1;
    private const uint D3DPRESENT_INTERVAL_IMMEDIATE = 0x80000000;
    private const uint D3DFMT_A8R8G8B8 = 21;
    private const uint D3DUSAGE_RENDERTARGET = 1;
    private const uint D3DPOOL_DEFAULT = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DPRESENT_PARAMETERS
    {
        public uint BackBufferWidth;
        public uint BackBufferHeight;
        public uint BackBufferFormat;
        public uint BackBufferCount;
        public uint MultiSampleType;
        public uint MultiSampleQuality;
        public uint SwapEffect;
        public nint hDeviceWindow;
        public int Windowed;
        public int EnableAutoDepthStencil;
        public uint AutoDepthStencilFormat;
        public uint Flags;
        public uint FullScreen_RefreshRateInHz;
        public uint PresentationInterval;
    }

    [DllImport("d3d9.dll", ExactSpelling = true)]
    private static extern int Direct3DCreate9Ex(uint sdkVersion, out nint ppD3D);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11SurfaceFromDXGISurface(nint dxgiSurface, out nint graphicsSurface);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDesktopWindow();

    private unsafe void CreateD3D9ExDevice()
    {
        int hr = Direct3DCreate9Ex(D3D_SDK_VERSION, out _d3d9Ex);
        Marshal.ThrowExceptionForHR(hr);

        nint hwnd = GetDesktopWindow();
        var pp = new D3DPRESENT_PARAMETERS
        {
            BackBufferWidth = 1,
            BackBufferHeight = 1,
            BackBufferFormat = D3DFMT_A8R8G8B8,
            BackBufferCount = 1,
            SwapEffect = D3DSWAPEFFECT_DISCARD,
            hDeviceWindow = hwnd,
            Windowed = 1,
            PresentationInterval = D3DPRESENT_INTERVAL_IMMEDIATE
        };

        // IDirect3D9Ex::CreateDeviceEx is at vtable index 20
        nint* vtable = *(nint**)_d3d9Ex;
        var createDeviceEx = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint, uint, D3DPRESENT_PARAMETERS*, nint, nint*, int>)vtable[20];
        nint device = 0;
        hr = createDeviceEx(
            _d3d9Ex,
            0,
            D3DDEVTYPE_HAL,
            hwnd,
            D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED | D3DCREATE_FPU_PRESERVE,
            &pp,
            0,
            &device);
        Marshal.ThrowExceptionForHR(hr);
        _d3d9DeviceEx = device;
    }

    private unsafe void CreateD3D9SharedSurfaceLocked(int width, int height, nint sharedHandle)
    {
        // IDirect3DDevice9::CreateTexture is at vtable index 23
        nint* devVtable = *(nint**)_d3d9DeviceEx;
        var createTexture = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, uint, nint*, nint*, int>)devVtable[23];
        nint tex = 0;
        nint handle = sharedHandle;
        int hr = createTexture(
            _d3d9DeviceEx,
            (uint)width,
            (uint)height,
            1,
            D3DUSAGE_RENDERTARGET,
            D3DFMT_A8R8G8B8,
            D3DPOOL_DEFAULT,
            &tex,
            &handle);
        Marshal.ThrowExceptionForHR(hr);
        _d3d9Texture = tex;

        // IDirect3DTexture9::GetSurfaceLevel is at vtable index 18
        nint* texVtable = *(nint**)_d3d9Texture;
        var getSurfaceLevel = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)texVtable[18];
        nint surface = 0;
        hr = getSurfaceLevel(_d3d9Texture, 0, &surface);
        Marshal.ThrowExceptionForHR(hr);
        _d3d9Surface = surface;
    }

    private static void ReleaseCom(ref nint ptr)
    {
        if (ptr != 0)
        {
            Marshal.Release(ptr);
            ptr = 0;
        }
    }

    #endregion
}
