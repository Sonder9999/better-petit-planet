using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class QuickCatchAssistPage : Page
{
    private readonly QuickCatchAssistViewModel _viewModel;

    public QuickCatchAssistPage(QuickCatchAssistViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedTo();
    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedFrom();
}

public sealed class BugCatchingPage(BugCatchingViewModel viewModel) : QuickCatchAssistPage(viewModel);
public sealed class BeachcombingPage(BeachcombingViewModel viewModel) : QuickCatchAssistPage(viewModel);
