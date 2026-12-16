using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Services;
using BetterPetitPlanet.UpdateCore;
using BetterPetitPlanet.View.Pages;
using BetterPetitPlanet.View.Pages.Beta;
using BetterPetitPlanet.ViewModel;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.View;

public partial class MainWindow : FluentWindow
{
    private readonly IConfigService _configService;
    private readonly UpdateService _updateService;
    private readonly INavigationViewPageProvider _pageProvider;
    private readonly Dictionary<string, (Type PageType, string Title, string Subtitle, RadioButton Button)> _navRoutes;
    private readonly Dictionary<Type, string> _typeToKey = new();

    private bool _startupUpdateCheckTriggered;
    private ScrollViewer? _currentScrollViewer;
    private double _targetOffset;
    private double _inputVelocity;
    private double _lastInputTime;
    private bool _isContinuousInput;
    private bool _isInertiaActive;
    private bool _isRenderingSubscribed;
    private DateTime _lastFrameTime = DateTime.Now;
    private readonly double _continuousLerpFactor = 0.35;
    private readonly double _discreteLerpFactor = 0.85;
    private readonly double _scrollSensitivity = 0.27;
    private readonly double _inertiaDecay = 0.94;
    private readonly double _minVelocity = 0.3;
    private const double TargetFps = 60.0;

    public MainWindowViewModel ViewModel { get; }
    public bool SuppressActivation { get; set; }

    public MainWindow(
        MainWindowViewModel viewModel,
        INavigationService navigationService,
        INavigationViewPageProvider pageProvider,
        IConfigService configService,
        UpdateService updateService)
    {
        ViewModel = viewModel;
        _configService = configService;
        _updateService = updateService;
        _pageProvider = pageProvider;
        DataContext = ViewModel;

        InitializeComponent();

        _navRoutes = new Dictionary<string, (Type, string, string, RadioButton)>(StringComparer.OrdinalIgnoreCase)
        {
            ["Home"] = (typeof(HomePage), "总览", "星布谷地桌面伴侣", NavHome),
            ["Market"] = (typeof(StarfriendMarketPage), "好星友市集", "菜市与商店高价扫描", NavMarket),
            ["Wiki"] = (typeof(RecipesPage), "菜谱图鉴", "全 166 道菜肴、食材与食用效果", NavWiki),
            ["Neighbors"] = (typeof(NeighborsPage), "友邻图鉴", "友邻立绘、亲密度奖励与喜好", NavNeighbors),
            ["StarseaMap"] = (typeof(StarseaMapPage), "星海地图", "星域星屿特产、生物与擅长友邻", NavStarseaMap),
            ["Compendium"] = (typeof(CompendiumPage), "万象收藏", "生物、植物、家具、服饰与材料全收集图鉴", NavCompendium),
            ["FlowerBreeding"] = (typeof(FlowerBreedingPage), "鲜花杂交", "12+ 种鲜花杂交颜色谱系图", NavFlowerBreeding),
            ["Trigger"] = (typeof(TriggerSettingsPage), "实时触发", "自动拾取与关键词过滤", NavTrigger),
            ["Music"] = (typeof(MusicPage), "自动演奏", "曲谱管理与乐器演奏", NavMusic),
            ["InstrumentSkins"] = (typeof(InstrumentSkinPage), "演奏皮肤", "七轨谱面主题预览与光效配置", NavInstrumentSkin),
            ["RhythmGame"] = (typeof(RhythmGamePage), "音游助手", "音频同步与节拍辅助", NavRhythm),
            ["BackpackScanner"] = (typeof(BackpackScannerPage), "背包扫描", "全量图标离线匹配与库存统计", NavBackpack),
            ["AutoFishing"] = (typeof(AutoFishingPage), "自动钓鱼", "鱼影识别、抛竿与张力收杆", NavFishing),
            ["Beachcombing"] = (typeof(BeachcombingPage), "赶海辅助", "高亮识别与半自动下钳", NavBeach),
            ["BugCatching"] = (typeof(BugCatchingPage), "捉虫辅助", "高亮识别与半自动挥网", NavBug),
            ["AutoTree"] = (typeof(AutoTreePage), "树木识别", "实时识别大树、竹子与仙人掌", NavTree),
            ["AutoFlower"] = (typeof(AutoFlowerPage), "花田识别", "实时识别盛开、花苞与花苗", NavFlower),
            ["MapScanner"] = (typeof(MapScannerPage), "地图扫描", "全景地图自动拼接", NavMap),
            ["BlueprintGuide"] = (typeof(BlueprintGuidePage), "蓝图施工", "蓝图对比与实时施工向导", NavBlueprintGuide),
            ["TreeFlowerFarm"] = (typeof(TreeFlowerFarmPage), "林花识别", "林木、花田与矿石实时识别", NavTreeFlower),
            ["DailyRoutine"] = (typeof(DailyRoutinePage), "每日待办", "自定义每日清单与打卡时间记录", NavDaily),
            ["ModelingPreview"] = (typeof(ModelingPreviewPage), "建模预览", "岛屿地形预览", NavModeling),
            ["MinimapNavigation"] = (typeof(MinimapNavigationPage), "小地图寻路", "路径规划与导航", NavMinimap),
            ["VisionLab"] = (typeof(VisionLabPage), "视觉实验室", "模型推理与实时预览", NavVisionLab),
            ["Hotkey"] = (typeof(HotkeyPage), "快捷键", "全局热键自定义", NavHotkey),
            ["Settings"] = (typeof(SettingsPage), "设置", "主题、小窗与系统选项", NavSettings)
        };

        foreach (var kv in _navRoutes)
        {
            _typeToKey[kv.Value.PageType] = kv.Key;
        }

        ViewModel.CompactModeRequested += (_, isCompact) => ApplyWindowDimensions(isCompact);
        ViewModel.NavigationRequested += (_, key) => NavigateByKey(key);

        if (ViewModel.CompactWindowMode)
        {
            Width = 960;
            Height = 600;
        }

        Application.Current.MainWindow = this;

        AddHandler(PreviewMouseWheelEvent, new MouseWheelEventHandler(OnGlobalPreviewMouseWheel), true);

        Loaded += (_, _) =>
        {
            ViewModel.UpdateAutoCollapseForWidth(ActualWidth);
            if (!SuppressActivation)
            {
                Navigate(typeof(HomePage));
                Activate();
                if (!_startupUpdateCheckTriggered)
                {
                    _startupUpdateCheckTriggered = true;
                    _ = CheckStartupUpdatesAsync();
                }
            }
        };
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            ViewModel.UpdateAutoCollapseForWidth(e.NewSize.Width);
        }
    }

    private void ApplyWindowDimensions(bool isCompact)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }

        Width = isCompact ? 960 : 1120;
        Height = isCompact ? 600 : 680;
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string key)
        {
            NavigateByKey(key);
        }
    }

    public bool NavigateByKey(string key)
    {
        if (string.Equals(key, "Recipes", StringComparison.OrdinalIgnoreCase))
        {
            key = "Wiki";
        }

        if (!_navRoutes.TryGetValue(key, out var route))
        {
            return false;
        }

        var page = _pageProvider.GetPage(route.PageType);
        if (page == null)
        {
            return false;
        }

        ViewModel.ActiveNavKey = key;
        ViewModel.CurrentPageTitle = route.Title;
        ViewModel.CurrentPageSubtitle = route.Subtitle;
        route.Button.IsChecked = true;
        EnsurePageThemeForeground(page);
        RootFrame.Navigate(page);
        return true;
    }

    public bool Navigate(Type pageType)
    {
        if (_typeToKey.TryGetValue(pageType, out var key))
        {
            return NavigateByKey(key);
        }

        var page = _pageProvider.GetPage(pageType);
        if (page == null)
        {
            return false;
        }

        EnsurePageThemeForeground(page);
        RootFrame.Navigate(page);
        return true;
    }

    private static void EnsurePageThemeForeground(object page)
    {
        if (page is Page wpfPage && wpfPage.ReadLocalValue(Page.ForegroundProperty) == DependencyProperty.UnsetValue)
        {
            wpfPage.SetResourceReference(Page.ForegroundProperty, "PetitTextPrimaryBrush");
        }
    }

    public void ShowWindow() => Show();

    public void CloseWindow() => Close();

    private async Task CheckStartupUpdatesAsync()
    {
        try
        {
            var general = _configService.Config.General;
            if (!general.AutoCheckUpdates)
            {
                return;
            }

            await Task.Delay(1200).ConfigureAwait(false);
            var result = await _updateService.CheckForUpdatesAsync().ConfigureAwait(false);
            if (result.Status != UpdateCheckStatus.UpdateAvailable || result.Manifest is null)
            {
                return;
            }

            var targetVersion = result.Manifest.Version.TrimStart('v', 'V');
            var skippedVersion = general.SkippedUpdateVersion?.TrimStart('v', 'V');
            if (string.Equals(targetVersion, skippedVersion, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await Dispatcher.InvokeAsync(async () =>
            {
                if (!IsLoaded)
                {
                    return;
                }

                var currentVersion = _updateService.CurrentVersion.TrimStart('v', 'V');
                var notes = string.IsNullOrWhiteSpace(result.Manifest.ReleaseNotes)
                    ? "包含最新功能改进与问题修复。"
                    : result.Manifest.ReleaseNotes.Trim();

                var contentPanel = new StackPanel { MaxWidth = 440 };
                contentPanel.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = $"当前版本：v{currentVersion} -> 最新版本：v{targetVersion}",
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 8),
                    TextWrapping = TextWrapping.Wrap
                });
                contentPanel.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = notes,
                    Margin = new Thickness(0, 0, 0, 10),
                    TextWrapping = TextWrapping.Wrap
                });
                contentPanel.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = "升级自动保留本地配置、曲谱与皮肤。",
                    FontSize = 12,
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.Wrap
                });

                var dialog = new ContentDialog(RootContentDialog)
                {
                    Title = $"发现新版本 v{targetVersion}",
                    Content = contentPanel,
                    PrimaryButtonText = "立即更新",
                    SecondaryButtonText = "跳过此版本",
                    CloseButtonText = "稍后提醒",
                    DefaultButton = ContentDialogButton.Primary
                };

                var dialogResult = await dialog.ShowAsync();
                if (dialogResult == ContentDialogResult.Primary)
                {
                    if (_updateService.TryLaunchUpdater(out var error))
                    {
                        Application.Current?.Shutdown();
                    }
                    else if (!string.IsNullOrWhiteSpace(error))
                    {
                        var errorDialog = new ContentDialog(RootContentDialog)
                        {
                            Title = "无法启动更新器",
                            Content = error,
                            CloseButtonText = "确定"
                        };
                        await errorDialog.ShowAsync();
                    }
                }
                else if (dialogResult == ContentDialogResult.Secondary)
                {
                    _configService.Config.General.SkippedUpdateVersion = targetVersion;
                    _configService.Save();
                }
            });
        }
        catch
        {
            // Startup update check is best-effort.
        }
    }

    private void OnGlobalPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scrollViewer = FindScrollViewerUnderMouse(e);
        if (scrollViewer == null)
            return;

        e.Handled = true;

        if (_currentScrollViewer != scrollViewer)
        {
            _currentScrollViewer = scrollViewer;
            if (scrollViewer.CanContentScroll)
            {
                scrollViewer.CanContentScroll = false;
                scrollViewer.UpdateLayout();
            }

            _targetOffset = scrollViewer.VerticalOffset;
        }

        double now = Environment.TickCount;
        double delta = e.Delta;
        double scrollAmount = delta * _scrollSensitivity;

        _targetOffset -= scrollAmount;
        _targetOffset = Math.Max(0, Math.Min(_targetOffset, scrollViewer.ScrollableHeight));

        bool isMouseWheel = Math.Abs(delta) >= 100;

        if (!isMouseWheel)
        {
            _isContinuousInput = true;
            _inputVelocity = -scrollAmount * 0.35;
        }
        else
        {
            _isContinuousInput = false;
            _inputVelocity = 0;
        }

        _isInertiaActive = false;
        _lastInputTime = now;

        if (!_isRenderingSubscribed)
        {
            _lastFrameTime = DateTime.Now;
            _isRenderingSubscribed = true;
            CompositionTarget.Rendering += OnCompositionTargetRendering;
        }
    }

    private ScrollViewer? FindScrollViewerUnderMouse(MouseWheelEventArgs e)
    {
        var current = e.OriginalSource as DependencyObject
                      ?? Mouse.DirectlyOver as DependencyObject;
        while (current != null)
        {
            if (current is ScrollViewer scrollViewer && scrollViewer.ScrollableHeight > 0)
            {
                return scrollViewer;
            }

            if (current is System.Windows.Controls.ListViewItem listViewItem
                && ItemsControl.ItemsControlFromItemContainer(listViewItem) is System.Windows.Controls.ListView listView)
            {
                var listScrollViewer = FindVisualChild<ScrollViewer>(listView);
                if (listScrollViewer is { ScrollableHeight: > 0 })
                {
                    return listScrollViewer;
                }
            }

            current = GetParent(current);
        }

        return null;
    }

    private static DependencyObject? GetParent(DependencyObject child)
    {
        if (child is ContentElement contentElement)
        {
            return ContentOperations.GetParent(contentElement)
                   ?? (contentElement as FrameworkContentElement)?.Parent;
        }

        if (child is FrameworkElement { Parent: not null } frameworkElement)
        {
            return frameworkElement.Parent;
        }

        return VisualTreeHelper.GetParent(child);
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        if (_currentScrollViewer == null)
            return;

        double current = _currentScrollViewer.VerticalOffset;
        double diff = _targetOffset - current;

        if (Math.Abs(diff) < 0.1 && Math.Abs(_inputVelocity) < _minVelocity)
        {
            if (_isRenderingSubscribed)
            {
                _isRenderingSubscribed = false;
                CompositionTarget.Rendering -= OnCompositionTargetRendering;
            }
            return;
        }

        double deltaTime = (DateTime.Now - _lastFrameTime).TotalSeconds;
        _lastFrameTime = DateTime.Now;
        deltaTime = Math.Min(deltaTime, 0.1);

        double dtScale = deltaTime * TargetFps;
        double effectiveLerp = _isContinuousInput ? _continuousLerpFactor : _discreteLerpFactor;
        double normalizedLerp = 1.0 - Math.Pow(1.0 - effectiveLerp, dtScale);
        double normalizedDecay = Math.Pow(_inertiaDecay, dtScale);

        double now = Environment.TickCount;
        double timeSinceLastInput = now - _lastInputTime;

        if (timeSinceLastInput > 80 && Math.Abs(diff) < 1.0)
        {
            _isInertiaActive = true;
        }

        if (_isInertiaActive)
        {
            if (Math.Abs(_inputVelocity) > _minVelocity)
            {
                _inputVelocity *= normalizedDecay;
                _targetOffset += _inputVelocity * dtScale;
                _targetOffset = Math.Max(0, Math.Min(_targetOffset, _currentScrollViewer.ScrollableHeight));
            }
            else
            {
                _isInertiaActive = false;
            }
        }

        diff = _targetOffset - current;
        if (Math.Abs(diff) > 0.1)
        {
            double newPosition = current + diff * normalizedLerp;
            _currentScrollViewer.ScrollToVerticalOffset(newPosition);
        }
    }

    private T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typedChild)
            {
                return typedChild;
            }
            var foundChild = FindVisualChild<T>(child);
            if (foundChild != null)
            {
                return foundChild;
            }
        }
        return null;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        CompositionTarget.Rendering -= OnCompositionTargetRendering;
        RemoveHandler(PreviewMouseWheelEvent, new MouseWheelEventHandler(OnGlobalPreviewMouseWheel));
        base.OnClosed(e);
        Application.Current?.Shutdown();
    }
}
