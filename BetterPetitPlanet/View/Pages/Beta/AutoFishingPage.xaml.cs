using System.Windows.Controls;
using System.Windows;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class AutoFishingPage : Page
{
    public AutoFishingPageViewModel ViewModel { get; }

    public AutoFishingPage(AutoFishingPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnFishingLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = FishingLayout.ActualWidth < 700;
        var columns = FishingLayout.ColumnDefinitions;
        columns[0].MinWidth = narrow ? 0 : 290;
        columns[0].MaxWidth = narrow ? double.PositiveInfinity : 390;
        columns[0].Width = new GridLength(1, GridUnitType.Star);
        columns[1].Width = new GridLength(narrow ? 0 : 14);
        columns[2].MinWidth = narrow ? 0 : 320;
        columns[2].Width = narrow ? new GridLength(0) : new GridLength(1.35, GridUnitType.Star);
        Grid.SetColumn(FishingPreview, narrow ? 0 : 2);
        Grid.SetRow(FishingPreview, narrow ? 1 : 0);
        FishingPreview.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(0);
    }
}
