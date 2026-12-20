using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class IslandCachePage : Page
{
    public IslandCachePageViewModel ViewModel { get; }

    public IslandCachePage(IslandCachePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        ViewModel.FocusRequested += MapViewport.FocusRegion;
    }

    private async void PageLoaded(object sender, RoutedEventArgs e) => await ViewModel.ActivateAsync();
    private void ZoomIn(object sender, RoutedEventArgs e) => MapViewport.Zoom(1.25);
    private void ZoomOut(object sender, RoutedEventArgs e) => MapViewport.Zoom(0.8);
}
