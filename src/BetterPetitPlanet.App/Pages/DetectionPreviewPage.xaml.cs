using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Pages;

public partial class DetectionPreviewPage : Page
{
    private readonly PageViewModel _viewModel;

    public DetectionPreviewPage(PageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedTo();
    private void OnPageUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnNavigatedFrom();
}

public sealed class BugDetectionPage(BugDetectionViewModel viewModel) : DetectionPreviewPage(viewModel);
