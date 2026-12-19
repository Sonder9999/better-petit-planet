using System.Windows;

namespace BetterPetitPlanet.App.Infrastructure;

public static class CardViewport
{
    public static readonly DependencyProperty TrackWidthProperty = DependencyProperty.RegisterAttached("TrackWidth",
        typeof(bool), typeof(CardViewport), new PropertyMetadata(false, OnTrackWidthChanged));

    public static void SetTrackWidth(DependencyObject element, bool value) => element.SetValue(TrackWidthProperty, value);
    public static bool GetTrackWidth(DependencyObject element) => (bool)element.GetValue(TrackWidthProperty);

    private static void OnTrackWidthChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement view)
            return;
        if ((bool)args.NewValue)
            view.SizeChanged += OnSizeChanged;
        else
            view.SizeChanged -= OnSizeChanged;
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.WidthChanged && sender is FrameworkElement { DataContext: ICardViewport viewport })
            viewport.SetViewportWidth(args.NewSize.Width);
    }
}
