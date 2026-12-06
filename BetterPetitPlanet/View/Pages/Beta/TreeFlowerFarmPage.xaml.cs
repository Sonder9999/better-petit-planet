using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class TreeFlowerFarmPage : Page
{
    public TreeFlowerFarmPageViewModel ViewModel { get; }

    public TreeFlowerFarmPage(TreeFlowerFarmPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
