using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Controls;

public partial class BetaBannerBar : UserControl
{
    public static readonly DependencyProperty MessageProperty =
        DependencyProperty.Register(nameof(Message), typeof(string), typeof(BetaBannerBar),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ContractHintProperty =
        DependencyProperty.Register(nameof(ContractHint), typeof(string), typeof(BetaBannerBar),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty StatusBadgeProperty =
        DependencyProperty.Register(nameof(StatusBadge), typeof(string), typeof(BetaBannerBar),
            new PropertyMetadata(string.Empty));

    public string Message
    {
        get => (string)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public string ContractHint
    {
        get => (string)GetValue(ContractHintProperty);
        set => SetValue(ContractHintProperty, value);
    }

    public string StatusBadge
    {
        get => (string)GetValue(StatusBadgeProperty);
        set => SetValue(StatusBadgeProperty, value);
    }

    public BetaBannerBar()
    {
        InitializeComponent();
        SetResourceReference(MessageProperty, "UI.Beta.DefaultMessage");
        SetResourceReference(ContractHintProperty, "UI.Beta.DefaultHint");
        SetResourceReference(StatusBadgeProperty, "UI.Beta.DefaultBadge");
    }
}
