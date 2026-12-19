using System.Windows.Controls;

namespace BetterPetitPlanet.App.Controls;

public partial class CompendiumDetailView : UserControl
{
    public CompendiumDetailView()
    {
        InitializeComponent();
    }

    internal void ScrollToTop() => DetailScrollViewer.ScrollToVerticalOffset(0);
}
