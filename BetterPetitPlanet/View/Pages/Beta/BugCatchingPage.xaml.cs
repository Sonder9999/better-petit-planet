using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class BugCatchingPage : Page
{
    public BugCatchingPageViewModel ViewModel { get; }

    public BugCatchingPage(BugCatchingPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
