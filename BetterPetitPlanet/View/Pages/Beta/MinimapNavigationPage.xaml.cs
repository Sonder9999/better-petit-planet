using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class MinimapNavigationPage : Page
{
    public MinimapNavigationPageViewModel ViewModel { get; }

    public MinimapNavigationPage(MinimapNavigationPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) => ViewModel.SetActive(true);
        Unloaded += (_, _) => ViewModel.SetActive(false);
    }

    private void OnMinimapLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = MinimapLayout.ActualWidth < 700;
        var columns = MinimapLayout.ColumnDefinitions;
        columns[1].Width = new GridLength(narrow ? 0 : 12);
        columns[2].Width = narrow ? new GridLength(0) : new GridLength(240);
        Grid.SetColumn(MinimapSidePanel, narrow ? 0 : 2);
        Grid.SetRow(MinimapSidePanel, narrow ? 1 : 0);
        MinimapSidePanel.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(0);
    }
}
