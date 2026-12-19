using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class SettingsPage : Page
{
    private readonly SettingsPageViewModel _viewModel;

    public SettingsPage(SettingsPageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedTo();
    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedFrom();
}
