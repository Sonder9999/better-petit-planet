using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class VisionLabPage : Page
{
    public VisionLabPageViewModel ViewModel { get; }

    public VisionLabPage(VisionLabPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
