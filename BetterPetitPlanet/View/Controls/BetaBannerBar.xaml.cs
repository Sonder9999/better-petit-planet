using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.View.Controls;

public partial class BetaBannerBar : UserControl
{
    public static readonly DependencyProperty MessageProperty =
        DependencyProperty.Register(nameof(Message), typeof(string), typeof(BetaBannerBar),
            new PropertyMetadata("Beta 实验功能预留界面 — 稍后将直接接入对应模块后端"));

    public static readonly DependencyProperty ContractHintProperty =
        DependencyProperty.Register(nameof(ContractHint), typeof(string), typeof(BetaBannerBar),
            new PropertyMetadata("已预留 DI 服务接口，迁移后端时仅需替换实现类注册。"));

    public static readonly DependencyProperty StatusBadgeProperty =
        DependencyProperty.Register(nameof(StatusBadge), typeof(string), typeof(BetaBannerBar),
            new PropertyMetadata("接口已预留"));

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
    }
}
