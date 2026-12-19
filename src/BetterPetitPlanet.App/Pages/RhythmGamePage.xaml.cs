using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class RhythmGamePage : Page
{
    private readonly RhythmGamePageViewModel _viewModel;

    public RhythmGamePage(RhythmGamePageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedTo();
    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedFrom();
}
