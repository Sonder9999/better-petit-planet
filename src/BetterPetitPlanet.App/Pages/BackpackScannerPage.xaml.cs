using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class BackpackScannerPage : Page
{
    public BackpackScannerPage(BackpackScannerPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
