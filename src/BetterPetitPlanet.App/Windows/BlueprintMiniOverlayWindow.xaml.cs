using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using BetterPetitPlanet.App.Pages;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.App.Windows;

public partial class BlueprintMiniOverlayWindow : Window
{
    private readonly BlueprintGuidePageViewModel _model;

    public BlueprintMiniOverlayWindow(BlueprintGuidePageViewModel model)
    {
        InitializeComponent();
        _model = model;
        DataContext = model;
        SourceInitialized += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            ApplyClickThrough();
        };
        Closed += (_, _) => model.PropertyChanged -= ModelChanged;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(_model.ClickThrough)) ApplyClickThrough();
        if (e.PropertyName == nameof(_model.FocusLabel)) Map.FocusRegion(null);
    }

    private void ApplyClickThrough()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (!WindowActivator.TrySetClickThrough(hwnd, _model.ClickThrough, out int errorCode) && errorCode != 0)
        {
            Trace.TraceWarning("BlueprintOverlayStyle {0}", errorCode);
            Close();
        }
    }

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void ZoomIn(object sender, RoutedEventArgs e) => Map.Zoom(1.25);
    private void ZoomOut(object sender, RoutedEventArgs e) => Map.Zoom(0.8);
    private void Reset(object sender, RoutedEventArgs e) => Map.FocusRegion(null);
    private void CloseOverlay(object sender, RoutedEventArgs e) => Close();
}
