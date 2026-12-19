using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.App.Pages;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.App;

public partial class MainWindow : FluentWindow
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, (Type PageType, string TitleKey, string? SubtitleKey, RadioButton Button)> _navRoutes;
    private readonly Dictionary<string, Page> _pageCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _allowClose;

    public event EventHandler? CloseRequested;
    public MainWindowViewModel ViewModel { get; }

    public MainWindow(MainWindowViewModel viewModel, IServiceProvider services)
    {
        ViewModel = viewModel;
        _services = services;
        DataContext = ViewModel;

        InitializeComponent();

        _navRoutes = new Dictionary<string, (Type, string, string?, RadioButton)>(StringComparer.OrdinalIgnoreCase)
        {
            ["Home"] = (typeof(HomePage), "UI.Page.Overview", "UI.Shell.Subtitle.Home", NavHome),
            ["StarfriendMarket"] = (typeof(StarfriendMarketPage), "UI.Page.StarfriendMarket", "UI.Shell.Subtitle.StarfriendMarket", NavMarket),
            ["TriggerSettings"] = (typeof(TriggerSettingsPage), "UI.Page.LiveTriggers", "UI.Shell.Subtitle.TriggerSettings", NavTrigger),
            ["Recipes"] = (typeof(RecipesPage), "UI.Page.RecipeGuide", "UI.Shell.Subtitle.Recipes", NavRecipes),
            ["Neighbors"] = (typeof(NeighborsPage), "UI.Page.NeighborGuide", "UI.Shell.Subtitle.Neighbors", NavNeighbors),
            ["StarseaMap"] = (typeof(StarseaMapPage), "UI.Page.StarseaMap", "UI.Shell.Subtitle.StarseaMap", NavStarseaMap),
            ["Compendium"] = (typeof(CompendiumPage), "UI.Page.Collections", "UI.Shell.Subtitle.Compendium", NavCompendium),
            ["FlowerBreeding"] = (typeof(FlowerBreedingPage), "UI.Page.FlowerBreeding", "UI.Shell.Subtitle.FlowerBreeding", NavFlowerBreeding),
            ["AutoInstrument"] = (typeof(AutoInstrumentPage), "UI.Page.AutoInstrument", "UI.Shell.Subtitle.AutoInstrument", NavMusic),
            ["InstrumentSkins"] = (typeof(InstrumentSkinPage), "UI.Instrument.Skins", "UI.Shell.Subtitle.InstrumentSkins", NavInstrumentSkins),
            ["RhythmGame"] = (typeof(RhythmGamePage), "UI.Page.RhythmAssistant", "UI.Shell.Subtitle.RhythmGame", NavRhythm),
            ["AutoFishing"] = (typeof(AutoFishingPage), "UI.Page.AutoFishing", "UI.Shell.Subtitle.AutoFishing", NavFishing),
            ["BugDetection"] = (typeof(BugDetectionPage), "UI.Page.BugDetection", "UI.Shell.Subtitle.BugDetection", NavBugDetection),
            ["DailyRoutine"] = (typeof(DailyRoutinePage), "UI.Page.DailyTodo", "UI.Shell.Subtitle.DailyRoutine", NavDaily),
            ["BlueprintGuide"] = (typeof(BlueprintGuidePage), "UI.Page.BlueprintGuide", "UI.Shell.Subtitle.BlueprintGuide", NavBlueprintGuide),
            ["MapScanner"] = (typeof(MapScannerPage), "UI.Page.MapScanner", "UI.Shell.Subtitle.MapScanner", NavMapScanner),
            ["VisionLab"] = (typeof(VisionLabPage), "UI.Page.VisionLab", "UI.Shell.Subtitle.VisionLab", NavVisionLab),
            ["Hotkey"] = (typeof(HotkeyPage), "UI.Page.Shortcuts", null, NavHotkey),
            ["Settings"] = (typeof(SettingsPage), "UI.Page.Settings", "UI.Shell.Subtitle.Settings", NavSettings)
        };

        ViewModel.NavigationRequested += (_, key) => NavigateByKey(key);
        Closing += OnWindowClosing;
    }

    public void OpenHome()
    {
        ViewModel.UpdateAutoCollapseForWidth(ActualWidth);
        NavigateByKey("Home");
    }

    public void PrepareToClose() => _allowClose = true;

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
            return;
        e.Cancel = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            ViewModel.UpdateAutoCollapseForWidth(e.NewSize.Width);
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string key)
            NavigateByKey(key);
    }

    private void OpenSettingsFromBanner_Click(object sender, RoutedEventArgs e) =>
        NavigateByKey("Settings");

    public bool NavigateByKey(string key)
    {
        if (key.Equals("BlueprintGuide", StringComparison.OrdinalIgnoreCase) && !ViewModel.BlueprintGuideEnabled)
            return false;
        if (!_navRoutes.TryGetValue(key, out var route))
            return false;

        if (!_pageCache.TryGetValue(key, out var page))
        {
            page = (Page)_services.GetRequiredService(route.PageType);
            _pageCache[key] = page;
        }

        ViewModel.ActiveNavKey = key;
        ViewModel.SetPageText(route.TitleKey, route.SubtitleKey);
        route.Button.IsChecked = true;

        if (page.ReadLocalValue(Page.ForegroundProperty) == DependencyProperty.UnsetValue)
            page.SetResourceReference(Page.ForegroundProperty, "PetitTextPrimaryBrush");

        RootFrame.Navigate(page);
        return true;
    }
}
