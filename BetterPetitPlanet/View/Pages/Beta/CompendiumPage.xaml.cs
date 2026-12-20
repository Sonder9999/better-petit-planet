using System;
using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class CompendiumPage : Page
{
    public CompendiumPageViewModel ViewModel { get; }

    public CompendiumPage(CompendiumPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Unloaded += (_, _) => ViewModel.SyncCommand.Cancel();

        ViewModel.ScrollToTopRequested += OnScrollToTopRequested;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        UpdateCardColumns(ListScrollViewer.ActualWidth);
        await ViewModel.EnsureInitializedAsync();
    }

    private void OnListAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            UpdateCardColumns(e.NewSize.Width);
    }

    private void UpdateCardColumns(double availableWidth)
    {
        if (availableWidth <= 0)
            return;

        double innerWidth = Math.Max(320, availableWidth - 36);
        int columns = Math.Clamp((int)Math.Floor(innerWidth / 168.0), 2, 7);
        ViewModel.CardColumns = columns;
    }

    private void OnScrollToTopRequested()
    {
        ListScrollViewer?.ScrollToVerticalOffset(0);
        DetailView?.ScrollToTop();
    }
}
