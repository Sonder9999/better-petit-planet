using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class BeachcombingPage : Page
{
    public BeachcombingPageViewModel ViewModel { get; }

    public BeachcombingPage(BeachcombingPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnBeachcombingLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = BeachcombingLayout.ActualWidth < 700;
        var columns = BeachcombingLayout.ColumnDefinitions;
        columns[0].MinWidth = narrow ? 0 : 280;
        columns[0].MaxWidth = narrow ? double.PositiveInfinity : 380;
        columns[0].Width = new GridLength(1, GridUnitType.Star);
        columns[1].Width = new GridLength(narrow ? 0 : 14);
        columns[2].MinWidth = narrow ? 0 : 320;
        columns[2].Width = narrow ? new GridLength(0) : new GridLength(1.4, GridUnitType.Star);
        Grid.SetColumn(BeachcombingPreview, narrow ? 0 : 2);
        Grid.SetRow(BeachcombingPreview, narrow ? 1 : 0);
        BeachcombingPreview.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(0);
    }
}
