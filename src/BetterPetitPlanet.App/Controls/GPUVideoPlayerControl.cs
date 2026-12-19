using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Media.Core;
using Windows.Media.Playback;
using MediaPlayer = Windows.Media.Playback.MediaPlayer;

namespace BetterPetitPlanet.App.Controls;

/// <summary>
/// High-performance GPU video player for WPF backed by WinRT <see cref="MediaPlayer"/>
/// (Media Foundation + DXVA/D3D11 hardware decode) and a zero-copy D3D11 -&gt; D3D9Ex -&gt; <see cref="D3DImage"/> bridge.
/// Matches Starward's hardware video pipeline without legacy WMP/MediaElement overhead.
/// </summary>
public sealed partial class GPUVideoPlayerControl : Border, IDisposable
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

    public int NaturalVideoWidth { get; private set; }
    public int NaturalVideoHeight { get; private set; }
    public bool HasSource => _mediaPlayer != null;

    public event EventHandler? MediaOpened;
    public event EventHandler? FirstFrameRendered;
    public event EventHandler<string>? MediaFailed;

    public GPUVideoPlayerControl()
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
            EnsureGPUDevices();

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
            Trace.TraceWarning("GPUVideoPlayerControl failed to initialize WinRT MediaPlayer or the GPU pipeline. Path={0} Error={1}", filePath, ex.Message);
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
            Trace.TraceWarning("GPUVideoPlayerControl playback failed. Error={0}", ex.Message);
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
                TryEnsureSharedSurfaceOnUIThread(w, h);
            }
            MediaOpened?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnPlayerMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        if (!ReferenceEquals(sender, _mediaPlayer)) return;

        string message = $"{args.Error}: {args.ErrorMessage} (0x{args.ExtendedErrorCode?.HResult:X8})";
        Trace.TraceInformation("GPUVideoPlayerControl decoding failed. Error={0}", message);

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
                    Trace.TraceWarning("{0}: {1}", "CopyFrameToVideoSurface failed", ex.Message);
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

                    if (TryEnsureSharedSurfaceOnUIThread(width, height))
                    {
                        lock (_gpuLock)
                        {
                            if (_winrtSurface != null && _d3d11Context != null)
                            {
                                sender.CopyFrameToVideoSurface(_winrtSurface);
                                _d3d11Context.Flush();
                            }
                        }

                        PresentDirtyRectOnUIThread(width, height);
                    }
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("{0}: {1}", "Surface creation on frame callback failed", ex.Message);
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

                PresentDirtyRectOnUIThread(width, height);
            }
            finally
            {
                Interlocked.Exchange(ref _framePending, 0);
            }
        });
    }

    private void PresentDirtyRectOnUIThread(int width, int height)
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
}
