using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.ViewModel.Pages;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.View.Pages;

public partial class HomePage : Page
{
    private bool _suppressCaptureCardExpandToggle;

    public HomePageViewModel ViewModel { get; }

    public HomePage(HomePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = ViewModel;
        InitializeComponent();
    }

    private void CaptureToggleButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _suppressCaptureCardExpandToggle = true;
    }

    private void CaptureToggleButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Dispatcher.BeginInvoke(() => _suppressCaptureCardExpandToggle = false, DispatcherPriority.Input);
    }

    private void CaptureCardExpander_ExpandedOrCollapsed(object sender, RoutedEventArgs e)
    {
        if (_suppressCaptureCardExpandToggle && sender is CardExpander expander)
        {
            _suppressCaptureCardExpandToggle = false;
            expander.IsExpanded = !expander.IsExpanded;
            e.Handled = true;
        }
    }

    private void BannerCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is UIElement element && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            element.Clip = new RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 8, 8);
        }
    }
}
