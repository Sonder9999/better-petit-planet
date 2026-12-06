using System.Windows.Controls;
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
}
