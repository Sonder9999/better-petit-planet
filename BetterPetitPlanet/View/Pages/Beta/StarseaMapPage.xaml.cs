using System;
using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using System.Windows.Input;


namespace BetterPetitPlanet.View.Pages.Beta;

public partial class StarseaMapPage : Page
{
    public StarseaMapPageViewModel ViewModel { get; }

    public StarseaMapPage(StarseaMapPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Unloaded += (_, _) => ViewModel.SyncCommand.Cancel();
        PreviewKeyDown += OnPagePreviewKeyDown;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.EnsureInitializedAsync();
    }

    private void OnPagePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!ViewModel.IsDetailOpen && !ViewModel.IsRightPanelPreviewOpen)
        {
            return;
        }

        if (e.Key == Key.Left && ViewModel.SelectPreviousIsletCommand.CanExecute(null))
        {
            ViewModel.SelectPreviousIsletCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Right && ViewModel.SelectNextIsletCommand.CanExecute(null))
        {
            ViewModel.SelectNextIsletCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (ViewModel.IsDetailOpen)
            {
                ViewModel.CloseDetailCommand.Execute(null);
                e.Handled = true;
            }
            else if (ViewModel.IsRightPanelPreviewOpen)
            {
                ViewModel.CloseRightPreviewCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}
