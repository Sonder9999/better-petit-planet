using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Wpf.Ui.Abstractions.Controls;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class AutoTreePage : Page, INavigableView<AutoTreePageViewModel>
{
    public AutoTreePageViewModel ViewModel { get; }

    public AutoTreePage(AutoTreePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
