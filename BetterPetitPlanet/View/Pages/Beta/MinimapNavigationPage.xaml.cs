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
}
