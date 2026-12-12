using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BetterPetitPlanet.View.Controls;

public partial class CompendiumDetailView : UserControl
{
    public CompendiumDetailView()
    {
        InitializeComponent();
    }

    internal void ScrollToTop() => DetailScrollViewer.ScrollToVerticalOffset(0);
}
