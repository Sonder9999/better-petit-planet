using System;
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
using BetterPetitPlanet.ViewModel;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.View;

public partial class MainWindow : FluentWindow, INavigationWindow
{
    private readonly IConfigService _configService;
    private readonly UpdateService _updateService;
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
        DataContext = ViewModel;

        InitializeComponent();

        SetPageService(pageProvider);
        navigationService.SetNavigationControl(RootNavigation);

        Application.Current.MainWindow = this;

        AddHandler(PreviewMouseWheelEvent, new MouseWheelEventHandler(OnGlobalPreviewMouseWheel), true);

        Loaded += (s, e) =>
        {
            Navigate(typeof(HomePage));
            Activate();
            if (!_startupUpdateCheckTriggered)
            {
                _startupUpdateCheckTriggered = true;
                _ = CheckStartupUpdatesAsync();
            }
        };
    }

    private async Task CheckStartupUpdatesAsync()
    {
        try
        {
            var general = _configService.Config.General;
            if (!general.AutoCheckUpdates)
            {
                return;
            }

            // Delay slightly so HomePage finishes initial render before any dialog appears.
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
                    Text = $"当前版本：v{currentVersion}  ->  最新版本：v{targetVersion}",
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
                    Text = "升级将自动保留 config 配置、个人曲谱与皮肤，无需手动卸载旧版。",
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
            // Startup update check is best-effort and must never interrupt normal launch.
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

    public INavigationView GetNavigation() => RootNavigation;

    public bool Navigate(Type pageType) => RootNavigation.Navigate(pageType);

    public void SetServiceProvider(IServiceProvider serviceProvider)
    {
    }

    public void SetPageService(INavigationViewPageProvider navigationViewPageProvider)
    {
        RootNavigation.SetPageProviderService(navigationViewPageProvider);
    }

    public void ShowWindow() => Show();

    public void CloseWindow() => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        // App owns the admission barrier and saves configuration within its common
        // asynchronous shutdown deadline while the dispatcher still pumps hook messages.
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
