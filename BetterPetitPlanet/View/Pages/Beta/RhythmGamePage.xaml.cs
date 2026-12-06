using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class RhythmGamePage : Page
{
    public RhythmGamePageViewModel ViewModel { get; }

    public RhythmGamePage(RhythmGamePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
