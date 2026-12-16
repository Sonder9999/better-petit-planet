using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages;

namespace BetterPetitPlanet.View.Pages;

public partial class BackpackScannerPage : Page
{
    public BackpackScannerPageViewModel ViewModel { get; }

    public BackpackScannerPage(BackpackScannerPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = ViewModel;
        InitializeComponent();
    }
}
