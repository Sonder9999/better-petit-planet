using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages;
using Wpf.Ui.Abstractions.Controls;

namespace BetterPetitPlanet.View.Pages;

public partial class StarfriendMarketPage : Page, INavigableView<StarfriendMarketPageViewModel>
{
    public StarfriendMarketPageViewModel ViewModel { get; }

    public StarfriendMarketPage(StarfriendMarketPageViewModel viewModel)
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
