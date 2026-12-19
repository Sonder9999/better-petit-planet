using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.App.Infrastructure;

namespace BetterPetitPlanet.App.Pages;

public partial class StarfriendMarketPage : Page
{
    private readonly StarfriendMarketPageViewModel _viewModel;

    public StarfriendMarketPage(StarfriendMarketPageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedTo();
    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedFrom();

    private void OpenOfficialMarket_Click(object sender, RoutedEventArgs e) =>
        ShellLinks.OpenURL("https://act.mihoyo.com/planet/event/e20261204market-r3pqf8/index.html?game_biz=hyg_cn");
}
