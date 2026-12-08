using System;
using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.Core.DataSources.Gameta;

namespace BetterPetitPlanet.View.Converters;

/// <summary>
/// WPF Image 附加属性：异步加载 Gameta 远端 WebP/PNG 图片（带内存+磁盘缓存与防竞态校验）。
/// </summary>
public static class RemoteImageHelper
{
    public static readonly DependencyProperty SourceUrlProperty =
        DependencyProperty.RegisterAttached(
            "SourceUrl",
            typeof(string),
            typeof(RemoteImageHelper),
            new PropertyMetadata(null, OnSourceUrlChanged));

    public static string? GetSourceUrl(DependencyObject obj) =>
        (string?)obj.GetValue(SourceUrlProperty);

    public static void SetSourceUrl(DependencyObject obj, string? value) =>
        obj.SetValue(SourceUrlProperty, value);

    private static async void OnSourceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
        {
            return;
        }

        string? url = e.NewValue as string;
        if (string.IsNullOrWhiteSpace(url))
        {
            image.Source = null;
            return;
        }

        var cache = GametaImageCacheService.Current;
        if (cache is null)
        {
            return;
        }

        var cached = cache.TryGetCached(url);
        if (cached is not null)
        {
            image.Source = cached;
            return;
        }

        image.Source = null;
        try
        {
            var loaded = await cache.GetImageAsync(url);
            if (loaded is not null && string.Equals(GetSourceUrl(image), url, StringComparison.Ordinal))
            {
                image.Source = loaded;
            }
        }
        catch
        {
            // 远端图片加载失败时保持占位背景
        }
    }
}
