using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class MapScannerPage : Page
{
    private readonly MapScannerPageViewModel _viewModel;

    public MapScannerPage(MapScannerPageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedTo();
    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedFrom();
}
