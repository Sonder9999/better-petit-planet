using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Wpf.Ui.Abstractions.Controls;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class AutoFlowerPage : Page, INavigableView<AutoFlowerPageViewModel>
{
    public AutoFlowerPageViewModel ViewModel { get; }

    public AutoFlowerPage(AutoFlowerPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
