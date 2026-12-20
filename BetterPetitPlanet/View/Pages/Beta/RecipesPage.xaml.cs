using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class RecipesPage : Page
{
    private readonly DispatcherTimer _resizeDebounceTimer;
    private double _pendingWidth;

    public RecipesPageViewModel ViewModel { get; }

    public RecipesPage(RecipesPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Unloaded += (_, _) => ViewModel.SyncCommand.Cancel();

        _resizeDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _resizeDebounceTimer.Tick += OnResizeDebounceTick;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (RecipeListHost.ActualWidth > 0)
        {
            ViewModel.UpdateColumnsForWidth(RecipeListHost.ActualWidth - 18);
        }
        await ViewModel.EnsureInitializedAsync();
    }

    private void OnRecipeListHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        _pendingWidth = e.NewSize.Width - 18;
        _resizeDebounceTimer.Stop();
        _resizeDebounceTimer.Start();
    }

    private void OnResizeDebounceTick(object? sender, EventArgs e)
    {
        _resizeDebounceTimer.Stop();
        if (_pendingWidth > 0)
        {
            ViewModel.UpdateColumnsForWidth(_pendingWidth);
        }
    }
}
