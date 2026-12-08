using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class StarseaMapPage : Page
{
    public StarseaMapPageViewModel ViewModel { get; }

    public StarseaMapPage(StarseaMapPageViewModel viewModel)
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
