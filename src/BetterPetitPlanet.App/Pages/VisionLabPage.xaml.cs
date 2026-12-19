using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class VisionLabPage : Page
{
    private readonly VisionLabPageViewModel _viewModel;

    public VisionLabPage(VisionLabPageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedTo();
    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedFrom();
}
