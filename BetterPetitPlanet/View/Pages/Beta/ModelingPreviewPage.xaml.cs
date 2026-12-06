using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class ModelingPreviewPage : Page
{
    public ModelingPreviewPageViewModel ViewModel { get; }

    public ModelingPreviewPage(ModelingPreviewPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
