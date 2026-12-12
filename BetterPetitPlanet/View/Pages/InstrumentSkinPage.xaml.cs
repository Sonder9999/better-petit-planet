using System;
using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.ViewModel.Pages;

namespace BetterPetitPlanet.View.Pages;

public partial class InstrumentSkinPage : Page
{
    public InstrumentSkinPageViewModel ViewModel { get; }

    public InstrumentSkinPage(InstrumentSkinPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        viewModel.DemoResetRequested += OnDemoResetRequested;
    }

    private void OnDemoResetRequested(object? sender, EventArgs e) => LivePlayfieldPreview.ResetDemo();

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.OnPageLoadedAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.OnPageUnloaded();
    }
}
