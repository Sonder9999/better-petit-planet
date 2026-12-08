using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class NeighborsPage : Page
{
    public NeighborsPageViewModel ViewModel { get; }

    public NeighborsPage(NeighborsPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnsureInitializedAsync();
    }
}
