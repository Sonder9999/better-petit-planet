using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BetterPetitPlanet.App.Infrastructure;

namespace BetterPetitPlanet.App.Converters;

public static class RemoteImageHelper
{
    public static RemoteImageLoader? DefaultLoader { get; set; }

    public static readonly DependencyProperty SourceURLProperty = DependencyProperty.RegisterAttached(
        "SourceURL", typeof(string), typeof(RemoteImageHelper), new PropertyMetadata(null, OnURLChanged));

    public static readonly DependencyProperty IsMarketProperty = DependencyProperty.RegisterAttached(
        "IsMarket", typeof(bool), typeof(RemoteImageHelper), new PropertyMetadata(false, OnURLChanged));

    public static readonly DependencyProperty DecodePixelWidthProperty = DependencyProperty.RegisterAttached(
        "DecodePixelWidth", typeof(int), typeof(RemoteImageHelper), new PropertyMetadata(0));

    private static readonly DependencyProperty RequestProperty = DependencyProperty.RegisterAttached(
        "Request", typeof(CancellationTokenSource), typeof(RemoteImageHelper));

    private static readonly DependencyProperty AttachedProperty = DependencyProperty.RegisterAttached(
        "Attached", typeof(bool), typeof(RemoteImageHelper), new PropertyMetadata(false));

    public static void SetSourceURL(DependencyObject target, string? value) => target.SetValue(SourceURLProperty, value);
    public static string? GetSourceURL(DependencyObject target) => (string?)target.GetValue(SourceURLProperty);

    public static void SetIsMarket(DependencyObject target, bool value) => target.SetValue(IsMarketProperty, value);
    public static bool GetIsMarket(DependencyObject target) => (bool)target.GetValue(IsMarketProperty);

    public static void SetDecodePixelWidth(DependencyObject target, int value) => target.SetValue(DecodePixelWidthProperty, value);
    public static int GetDecodePixelWidth(DependencyObject target) => (int)target.GetValue(DecodePixelWidthProperty);

    private static void OnURLChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Image image)
            return;

        if (!(bool)image.GetValue(AttachedProperty))
        {
            image.SetValue(AttachedProperty, true);
            image.Loaded += (_, _) => Start(image);
            image.Unloaded += (_, _) => Cancel(image);
        }

        if (image.IsLoaded)
            Start(image);
    }

    private static void Cancel(Image image)
    {
        if (image.GetValue(RequestProperty) is CancellationTokenSource request)
        {
            image.ClearValue(RequestProperty);
            request.Cancel();
        }
        image.Source = null;
    }

    private static async void Start(Image image)
    {
        Cancel(image);
        var loader = DefaultLoader;
        if (loader is null || GetSourceURL(image) is not { Length: > 0 } url)
            return;

        using var request = new CancellationTokenSource();
        image.SetValue(RequestProperty, request);
        try
        {
            var source = await loader.LoadAsync(url, GetIsMarket(image), request.Token);
            await image.Dispatcher.InvokeAsync(() =>
            {
                if (image.IsLoaded &&
                    ReferenceEquals(image.GetValue(RequestProperty), request) &&
                    GetSourceURL(image) == url)
                {
                    image.Source = source;
                }
            }, DispatcherPriority.Background, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || image.Dispatcher.HasShutdownStarted)
        {
        }
        catch (Exception error)
        {
            Trace.TraceWarning("UI.RemoteImageFailed ErrorType={0}", error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(image.GetValue(RequestProperty), request))
                image.ClearValue(RequestProperty);
        }
    }
}
