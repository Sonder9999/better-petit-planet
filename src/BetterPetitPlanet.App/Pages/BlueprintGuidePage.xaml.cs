using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.App.Windows;

namespace BetterPetitPlanet.App.Pages;

public partial class BlueprintGuidePage : Page
{
    private readonly BlueprintGuidePageViewModel _model;
    private readonly MainWindowViewModel _shell;
    private BlueprintMiniOverlayWindow? _overlay;

    public BlueprintGuidePage(BlueprintGuidePageViewModel model, MainWindowViewModel shell)
    {
        _model = model;
        _shell = shell;
        InitializeComponent();
        DataContext = model;
        model.FocusRequested += Map.FocusRegion;
    }

    private async void PageLoaded(object sender, RoutedEventArgs e) => await _model.ActivateAsync();

    private void GoHome(object sender, RoutedEventArgs e)
    {
        _model.Confirmed = false;
        _shell.RequestNavigate("Home");
    }

    private void ZoomIn(object sender, RoutedEventArgs e) => Map.Zoom(1.25);
    private void ZoomOut(object sender, RoutedEventArgs e) => Map.Zoom(0.8);

    private void ToggleOverlay(object sender, RoutedEventArgs e)
    {
        if (_overlay is not null)
        {
            _overlay.Close();
            return;
        }

        _overlay = new BlueprintMiniOverlayWindow(_model) { Owner = Window.GetWindow(this) };
        _overlay.Closed += (_, _) =>
        {
            _overlay = null;
            _model.OverlayOpen = false;
        };
        _model.OverlayOpen = true;
        _overlay.Show();
    }
}
