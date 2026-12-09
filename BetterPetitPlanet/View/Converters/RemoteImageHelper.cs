using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BetterPetitPlanet.Core.DataSources.Gameta;

namespace BetterPetitPlanet.View.Converters;

/// <summary>
/// WPF Image 附加属性：异步加载 Gameta 远端 WebP/PNG 图片。
/// 针对虚拟化容器回收复用进行了令牌防竞态校验、Unloaded 取消及 Background 优先级回流优化。
/// </summary>
public static class RemoteImageHelper
{
    private static long _globalRequestSequence;

    public static readonly DependencyProperty SourceUrlProperty =
        DependencyProperty.RegisterAttached(
            "SourceUrl",
            typeof(string),
            typeof(RemoteImageHelper),
            new PropertyMetadata(null, OnSourceUrlChanged));

    private static readonly DependencyProperty RequestTokenProperty =
        DependencyProperty.RegisterAttached(
            "RequestToken",
            typeof(long),
            typeof(RemoteImageHelper),
            new PropertyMetadata(0L));

    private static readonly DependencyProperty LifecycleHookedProperty =
        DependencyProperty.RegisterAttached(
            "LifecycleHooked",
            typeof(bool),
            typeof(RemoteImageHelper),
            new PropertyMetadata(false));

    public static string? GetSourceUrl(DependencyObject obj) =>
        (string?)obj.GetValue(SourceUrlProperty);

    public static void SetSourceUrl(DependencyObject obj, string? value) =>
        obj.SetValue(SourceUrlProperty, value);

    private static long NextRequestToken(DependencyObject obj)
    {
        long token = Interlocked.Increment(ref _globalRequestSequence);
        obj.SetValue(RequestTokenProperty, token);
        return token;
    }

    private static long GetRequestToken(DependencyObject obj) =>
        (long)obj.GetValue(RequestTokenProperty);

    private static void EnsureLifecycleHooked(Image image)
    {
        if ((bool)image.GetValue(LifecycleHookedProperty))
        {
            return;
        }

        image.SetValue(LifecycleHookedProperty, true);
        image.Unloaded += OnImageUnloaded;
        image.Loaded += OnImageLoaded;
    }

    private static void OnImageUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image) return;
        // 递增令牌使在途异步回调失效，防止已回收容器被旧请求回填
        NextRequestToken(image);
    }

    private static void OnImageLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image) return;
        if (image.Source is not null) return;
        string? url = GetSourceUrl(image);
        if (!string.IsNullOrWhiteSpace(url))
        {
            LoadForImage(image, url);
        }
    }

    private static void OnSourceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
        {
            return;
        }

        EnsureLifecycleHooked(image);

        string? url = e.NewValue as string;
        if (string.IsNullOrWhiteSpace(url))
        {
            NextRequestToken(image);
            image.Source = null;
            return;
        }

        LoadForImage(image, url);
    }

    private static async void LoadForImage(Image image, string url)
    {
        long token = NextRequestToken(image);

        var cache = GametaImageCacheService.Current;
        if (cache is null)
        {
            return;
        }

        // 命中内存缓存时直接同步赋值，零调度开销
        var cached = cache.TryGetCached(url);
        if (cached is not null)
        {
            image.Source = cached;
            return;
        }

        image.Source = null;
        try
        {
            var loaded = await cache.GetImageAsync(url).ConfigureAwait(false);
            if (loaded is null)
            {
                return;
            }

            // 磁盘/网络解码结果以低优先级分批回流 UI，避免单帧赋值尖峰
            await image.Dispatcher.InvokeAsync(() =>
            {
                if (GetRequestToken(image) == token
                    && string.Equals(GetSourceUrl(image), url, StringComparison.Ordinal))
                {
                    image.Source = loaded;
                }
            }, DispatcherPriority.Background);
        }
        catch
        {
            // 远端图片加载失败或调度器关闭时保持占位背景
        }
    }
}
