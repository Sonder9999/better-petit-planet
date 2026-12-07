using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Serilog;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinRT;
using MediaPlayer = Windows.Media.Playback.MediaPlayer;
using static Vortice.Direct3D11.D3D11;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// High-performance GPU video player for WPF backed by WinRT <see cref="MediaPlayer"/>
/// (Media Foundation + DXVA/D3D11 hardware decode) and a zero-copy D3D11 -&gt; D3D9Ex -&gt; <see cref="D3DImage"/> bridge.
/// Matches Starward's hardware video pipeline without legacy WMP/MediaElement overhead.
/// </summary>
public sealed class GpuVideoPlayerControl : Border, IDisposable
{
    private readonly Image _image;
    private readonly D3DImage _d3dImage;
    private readonly object _gpuLock = new();

    private MediaPlayer? _mediaPlayer;
    private string? _currentPath;
    private bool _shouldBePlaying;
    private bool _isSessionLocked;
    private bool _firstFrameRaised;
    private bool _disposed;
    private int _framePending;
    private int _surfaceGeneration;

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

    public int NaturalVideoWidth { get; private set; }
    public int NaturalVideoHeight { get; private set; }
    public bool HasSource => _mediaPlayer != null;

    public event EventHandler? MediaOpened;
    public event EventHandler? FirstFrameRendered;
    public event EventHandler<string>? MediaFailed;

    public GpuVideoPlayerControl()
    {
        _d3dImage = new D3DImage();
        _d3dImage.IsFrontBufferAvailableChanged += OnIsFrontBufferAvailableChanged;

        _image = new Image
        {
            Source = _d3dImage,
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            SnapsToDevicePixels = false
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.Linear);

        Child = _image;
        IsHitTestVisible = false;

        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public void Open(string filePath, bool autoPlay)
    {
        if (_disposed) return;

        StopAndUnload();

        _currentPath = filePath;
        _shouldBePlaying = autoPlay;
        _firstFrameRaised = false;
        NaturalVideoWidth = 0;
        NaturalVideoHeight = 0;

        try
        {
            EnsureGpuDevices();

            var player = new MediaPlayer
            {
                IsLoopingEnabled = true,
                IsMuted = true,
                Volume = 0,
                IsVideoFrameServerEnabled = true,
                Source = MediaSource.CreateFromUri(new Uri(filePath, UriKind.Absolute))
            };
            player.CommandManager.IsEnabled = false;
            player.SystemMediaTransportControls.IsEnabled = false;
            player.MediaOpened += OnPlayerMediaOpened;
            player.VideoFrameAvailable += OnPlayerVideoFrameAvailable;
            player.MediaFailed += OnPlayerMediaFailed;

            _mediaPlayer = player;
            if (autoPlay && !_isSessionLocked)
            {
                player.Play();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "GpuVideoPlayerControl 初始化 WinRT MediaPlayer / GPU 管线失败: {Path}", filePath);
            StopAndUnload();
            MediaFailed?.Invoke(this, ex.Message);
        }
    }

    public void Play()
    {
        if (_disposed) return;
        _shouldBePlaying = true;
        if (_isSessionLocked) return;

        try
        {
            _mediaPlayer?.Play();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "GpuVideoPlayerControl Play failed");
        }
    }

    public void Pause()
    {
        _shouldBePlaying = false;
        try
        {
            _mediaPlayer?.Pause();
        }
        catch
        {
            // Ignored
        }
    }

    public void StopAndUnload()
    {
        _shouldBePlaying = false;
        _currentPath = null;
        _firstFrameRaised = false;
        Interlocked.Increment(ref _surfaceGeneration);
        Interlocked.Exchange(ref _framePending, 0);

        var player = _mediaPlayer;
        _mediaPlayer = null;
        if (player != null)
        {
            try
            {
                player.MediaOpened -= OnPlayerMediaOpened;
                player.VideoFrameAvailable -= OnPlayerVideoFrameAvailable;
                player.MediaFailed -= OnPlayerMediaFailed;
                player.Pause();
                player.Dispose();
            }
            catch
            {
                // Ignored
            }
        }

        ClearBackBufferAndSurfaces();
    }

    private void OnPlayerMediaOpened(MediaPlayer sender, object args)
    {
        if (!ReferenceEquals(sender, _mediaPlayer)) return;

        int w = (int)sender.PlaybackSession.NaturalVideoWidth;
        int h = (int)sender.PlaybackSession.NaturalVideoHeight;
        NaturalVideoWidth = w;
        NaturalVideoHeight = h;

        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!ReferenceEquals(sender, _mediaPlayer)) return;
            if (w > 0 && h > 0)
            {
                TryEnsureSharedSurfaceOnUiThread(w, h);
            }
            MediaOpened?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnPlayerMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        if (!ReferenceEquals(sender, _mediaPlayer)) return;

        string message = $"{args.Error}: {args.ErrorMessage} (0x{args.ExtendedErrorCode?.HResult:X8})";
        Log.Warning("GpuVideoPlayerControl 解码失败: {Message}", message);

        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!ReferenceEquals(sender, _mediaPlayer)) return;
            StopAndUnload();
            MediaFailed?.Invoke(this, message);
        });
    }

    private void OnPlayerVideoFrameAvailable(MediaPlayer sender, object args)
    {
        if (_disposed || !ReferenceEquals(sender, _mediaPlayer)) return;

        // 非阻塞丢帧保护（同 Starward 的 SemaphoreSlim.Wait(0)），UI 忙时直接跳过当前帧，绝不堆积任务
        if (Interlocked.Exchange(ref _framePending, 1) != 0)
        {
            return;
        }

        int generation = Volatile.Read(ref _surfaceGeneration);
        int width = (int)sender.PlaybackSession.NaturalVideoWidth;
        int height = (int)sender.PlaybackSession.NaturalVideoHeight;
        if (width <= 0 || height <= 0)
        {
            Interlocked.Exchange(ref _framePending, 0);
            return;
        }

        bool copied = false;
        bool needCreateSurface = false;

        lock (_gpuLock)
        {
            if (_winrtSurface == null || _surfaceWidth != width || _surfaceHeight != height)
            {
                needCreateSurface = true;
            }
            else if (_d3d11Context != null)
            {
                try
                {
                    // 全程 GPU 显存内零拷贝
                    sender.CopyFrameToVideoSurface(_winrtSurface);
                    _d3d11Context.Flush();
                    copied = true;
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "CopyFrameToVideoSurface failed");
                }
            }
        }

        if (needCreateSurface)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                try
                {
                    if (_disposed || !ReferenceEquals(sender, _mediaPlayer) || Volatile.Read(ref _surfaceGeneration) != generation)
                    {
                        return;
                    }

                    if (TryEnsureSharedSurfaceOnUiThread(width, height))
                    {
                        lock (_gpuLock)
                        {
                            if (_winrtSurface != null && _d3d11Context != null)
                            {
                                sender.CopyFrameToVideoSurface(_winrtSurface);
                                _d3d11Context.Flush();
                            }
                        }

                        PresentDirtyRectOnUiThread(width, height);
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Surface creation on frame callback failed");
                }
                finally
                {
                    Interlocked.Exchange(ref _framePending, 0);
                }
            });
            return;
        }

        if (!copied)
        {
            Interlocked.Exchange(ref _framePending, 0);
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            try
            {
                if (_disposed || !ReferenceEquals(sender, _mediaPlayer) || Volatile.Read(ref _surfaceGeneration) != generation)
                {
                    return;
                }

                PresentDirtyRectOnUiThread(width, height);
            }
            finally
            {
                Interlocked.Exchange(ref _framePending, 0);
            }
        });
    }

    private void PresentDirtyRectOnUiThread(int width, int height)
    {
        if (!_d3dImage.IsFrontBufferAvailable || _d3d9Surface == 0)
        {
            return;
        }

        _d3dImage.Lock();
        try
        {
            _d3dImage.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally
        {
            _d3dImage.Unlock();
        }

        if (!_firstFrameRaised)
        {
            _firstFrameRaised = true;
            FirstFrameRendered?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnIsFrontBufferAvailableChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_disposed) return;

        if (_d3dImage.IsFrontBufferAvailable && _d3d9Surface != 0)
        {
            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _d3d9Surface, enableSoftwareFallback: true);
                if (_surfaceWidth > 0 && _surfaceHeight > 0)
                {
                    _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _surfaceWidth, _surfaceHeight));
                }
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (_disposed) return;

        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _isSessionLocked = true;
            try { _mediaPlayer?.Pause(); } catch { }
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _isSessionLocked = false;
            if (_shouldBePlaying)
            {
                try { _mediaPlayer?.Play(); } catch { }
            }
        }
    }

    private void EnsureGpuDevices()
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

    private bool TryEnsureSharedSurfaceOnUiThread(int width, int height)
    {
        try
        {
            EnsureGpuDevices();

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
            Log.Warning(ex, "GpuVideoPlayerControl 创建 D3D11/D3D9Ex 共享纹理失败 ({Width}x{Height})", width, height);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _d3dImage.IsFrontBufferAvailableChanged -= OnIsFrontBufferAvailableChanged;

        StopAndUnload();

        lock (_gpuLock)
        {
            DisposeSurfacesLocked();
            ReleaseCom(ref _d3d9DeviceEx);
            ReleaseCom(ref _d3d9Ex);

            _d3d11Context?.Dispose();
            _d3d11Context = null;

            _d3d11Device?.Dispose();
            _d3d11Device = null;
        }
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
