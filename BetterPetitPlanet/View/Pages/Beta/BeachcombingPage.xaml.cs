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
}
