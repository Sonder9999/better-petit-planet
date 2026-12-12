using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class DailyRoutinePage : Page
{
    public DailyRoutinePageViewModel ViewModel { get; }

    public DailyRoutinePage(DailyRoutinePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.OnNavigatedTo();
    }
}
