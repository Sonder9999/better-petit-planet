using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using BetterPetitPlanet.Core.ChildSession;
using BetterPetitPlanet.Core.Config;
using Serilog;

namespace BetterPetitPlanet.View.Windows;

public partial class ChildSessionWindow : Window
{
    private readonly ChildSessionService _service;
    private ChildSessionConfig Config => _service.Settings;
    private bool _closing;
    private uint? _id;
    private CancellationTokenSource? _forwarding;
    private MouseCursorCapture? _capture;
    private RawInputMouseMonitor? _monitor;

    internal ChildSessionWindow(ChildSessionService service)
    {
        _service = service;
        InitializeComponent();
        Module.ItemsSource = ChildSessionModules.Names;
        Module.SelectedIndex = 0;
        Resolution.ItemsSource = new[] { "1280 × 720", "1600 × 900", "1920 × 1080", "2560 × 1440",
            $"{Config.DesktopWidth} × {Config.DesktopHeight}" }.Distinct().ToArray();
        Watch.IsChecked = Config.WatchModeEnabled;
        Mute.IsChecked = Config.AudioMuted;
        Pin.IsChecked = Topmost = Config.TopmostEnabled;
        Ratio.IsChecked = Config.KeepAspectRatio;
        var area = SystemParameters.WorkArea;
        Width = Math.Clamp(double.IsFinite(Config.WindowWidth) ? Config.WindowWidth : 960, MinWidth, Math.Max(MinWidth, area.Width));
        Height = Math.Clamp(double.IsFinite(Config.WindowHeight) ? Config.WindowHeight : 576, MinHeight, Math.Max(MinHeight, area.Height));
        if (double.IsFinite(Config.WindowLeft) && double.IsFinite(Config.WindowTop) &&
            area.IntersectsWith(new Rect(Config.WindowLeft, Config.WindowTop, Width, Height)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Clamp(Config.WindowLeft, area.Left, Math.Max(area.Left, area.Right - Width));
            Top = Math.Clamp(Config.WindowTop, area.Top, Math.Max(area.Top, area.Bottom - Height));
        }
    }

    internal void ShowMonitor()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
    }

    internal void Attach(RdpActiveXHost? host)
    {
        Desktop.Child = host;
        Fit();
        Desktop.UpdateLayout();
    }

    internal void Refresh(ChildSessionState state, uint? id, ChildControlResponse? snapshot, string latest, string detail)
    {
        if (_id != id) LogLines.Items.Clear();
        _id = id;
        bool connected = state == ChildSessionState.Connected;
        bool online = connected && snapshot != null;
        if (!online) Unlock();
        Light.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, online ? "PetitAccentGreenBrush" : "PetitTextMutedBrush");
        AssistantLabel.Text = online ? "助手在线" : "启动分身助手";
        Assistant.IsEnabled = connected && !online;
        Game.IsEnabled = connected && snapshot?.GameRunning != true;
        StartModule.IsEnabled = StopModule.IsEnabled = StopAll.IsEnabled = online;
        Mouse3D.IsEnabled = online && !Config.WatchModeEnabled;
        Retry.Visibility = state == ChildSessionState.Faulted ? Visibility.Visible : Visibility.Collapsed;
        Logoff.IsEnabled = state != ChildSessionState.Disconnecting;
        Configure.IsEnabled = Mute.IsEnabled = connected;
        LogButton.IsEnabled = LogLines.Items.Count > 0;
        string title = state switch
        {
            ChildSessionState.CheckingEnv => "环境检查",
            ChildSessionState.Starting => "启动中",
            ChildSessionState.Connecting => "连接中",
            ChildSessionState.Connected => "已连接",
            ChildSessionState.Disconnecting => "注销中",
            ChildSessionState.Faulted => "连接异常",
            _ => "已断开"
        };
        Status.Text = $"会话 {id?.ToString() ?? "—"} · {title}" + (online
            ? snapshot!.Capturing ? " · 捕获中" : snapshot.GameRunning ? " · 游戏在线" : " · 游戏未开"
            : " · 助手离线");
        Summary.Text = online && snapshot!.Modules.Length > 0
            ? string.Join("、", snapshot.Modules.Select(key => ChildSessionModules.Names.TryGetValue(key, out var name) ? name : key))
            : "暂无运行模块";
        string message = detail.Length > 0 ? detail : latest;
        if (Latest.ToolTip is TextBlock tooltip && tooltip.Text == message) return;
        Latest.Text = message.Length <= 18 && !message.Contains('\n') ? message :
            detail.Length > 0 ? "悬停查看详情" : $"最新日志 · {message[..Math.Min(8, message.Length)]}";
        Latest.ToolTip = new TextBlock { Text = message, MaxWidth = 480, TextWrapping = TextWrapping.Wrap };
    }

    internal void AppendLog(string message)
    {
        LogLines.Items.Insert(0, message);
        if (LogLines.Items.Count > 80) LogLines.Items.RemoveAt(80);
    }

    private void ShowLogs(object sender, RoutedEventArgs e) => LogPopup.IsOpen = true;

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex)
        {
            Log.Error(ex, "分身操作失败");
            if (IsVisible && !_closing) MessageBox.Show(this, ex.Message, "分身操作失败");
        }
    }

    private async void LaunchGame(object sender, RoutedEventArgs e) => await RunAsync(() => _service.LaunchAsync(false));
    private async void LaunchAssistant(object sender, RoutedEventArgs e) => await RunAsync(() => _service.LaunchAsync(true));
    private async void RetryConnection(object sender, RoutedEventArgs e) => await RunAsync(() => _service.StartAsync());
    private async void StartClicked(object sender, RoutedEventArgs e) =>
        await RunAsync(() => _service.CommandAsync("start_module", (string)Module.SelectedValue));
    private async void StopClicked(object sender, RoutedEventArgs e)
    {
        Unlock();
        await RunAsync(() => _service.CommandAsync(sender == StopAll ? "stop_all" : "stop_module", (string)Module.SelectedValue));
    }

    private async void LogoffClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "停止任务并注销分身？未保存的内容会丢失。", "注销分身",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            await RunAsync(_service.LogoffAsync);
    }

    private void WatchChanged(object sender, RoutedEventArgs e)
    {
        Config.WatchModeEnabled = Watch.IsChecked == true;
        _service.ApplyWatchMode();
        Mouse3D.IsEnabled = !Config.WatchModeEnabled && StartModule.IsEnabled;
        _service.Save();
    }

    private async void MouseChanged(object sender, RoutedEventArgs e)
    {
        Unlock();
        if (Mouse3D.IsChecked != true || Config.WatchModeEnabled || _id == null) return;
        using var cancellation = new CancellationTokenSource();
        _forwarding = cancellation;
        try
        {
            var client = new ChildSessionMouseInputClient();
            await client.RunAsync(_id.Value, _service.ProcessName, () =>
            {
                if (!IsActive || !IsVisible || Desktop.Child is not RdpActiveXHost host)
                    throw new InvalidOperationException("请保持分身窗口激活");
                if (!host.FocusInput()) throw new InvalidOperationException("分身输入窗口未就绪");
                _monitor = new RawInputMouseMonitor((HwndSource)PresentationSource.FromVisual(this), client.Move);
                _capture = new MouseCursorCapture(host.RectangleToScreen(host.ClientRectangle));
                ComponentDispatcher.ThreadFilterMessage += OnCapturedKey;
            }, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "鼠标转发停止");
            if (_forwarding == cancellation)
            {
                Unlock();
                if (IsActive) MessageBox.Show(this, ex.Message, "鼠标转发停止");
            }
        }
        finally { if (_forwarding == cancellation) Unlock(); }
    }

    // Also handle the local message path if the global observer is recovering.
    private void OnCapturedKey(ref MSG message, ref bool handled)
    {
        if (message.message is 0x100 or 0x104 && message.wParam.ToInt32() is 0x12 or 0x1B)
        {
            Unlock();
            handled = true;
        }
    }

    internal void Unlock()
    {
        if (_forwarding == null) return;
        ComponentDispatcher.ThreadFilterMessage -= OnCapturedKey;
        _forwarding.Cancel();
        _forwarding = null;
        _capture?.Dispose();
        _capture = null;
        _monitor?.Dispose();
        _monitor = null;
        Mouse3D.IsChecked = false;
    }

    private void OnDeactivate(object? sender, EventArgs e) => Unlock();
    private void OnMove(object? sender, EventArgs e) => Unlock();
    private void OnResize(object sender, SizeChangedEventArgs e) => Unlock();

    private void OpenOptions(object sender, RoutedEventArgs e)
    {
        Resolution.SelectedItem = $"{Config.DesktopWidth} × {Config.DesktopHeight}";
        Smart.IsChecked = Config.SmartSizingEnabled;
        Keys.IsChecked = Config.SendSystemShortcutsToRemote;
        AutoGame.IsChecked = Config.AutoLaunchGame;
        AutoApp.IsChecked = Config.AutoLaunchChildApp;
        Options.PlacementTarget = (UIElement)sender;
        Options.IsOpen = true;
    }

    private void ApplyOptions(object sender, RoutedEventArgs e)
    {
        Options.IsOpen = false;
        var size = ((string)Resolution.SelectedItem).Split('×');
        bool reconnect = Config.DesktopWidth != int.Parse(size[0]) || Config.DesktopHeight != int.Parse(size[1])
            || Config.SmartSizingEnabled != Smart.IsChecked || Config.SendSystemShortcutsToRemote != Keys.IsChecked;
        Config.DesktopWidth = int.Parse(size[0]);
        Config.DesktopHeight = int.Parse(size[1]);
        Config.SmartSizingEnabled = Smart.IsChecked == true;
        Config.SendSystemShortcutsToRemote = Keys.IsChecked == true;
        Config.AutoLaunchGame = AutoGame.IsChecked == true;
        Config.AutoLaunchChildApp = AutoApp.IsChecked == true;
        if (reconnect) Reconnect(sender, e);
        else _service.Save();
    }

    private async void Reconnect(object sender, RoutedEventArgs e)
    {
        Config.AudioMuted = Mute.IsChecked == true;
        _service.Save();
        await RunAsync(() => _service.StartAsync(settingsChanged: true));
    }

    private void DisplayChanged(object sender, RoutedEventArgs e)
    {
        Topmost = Config.TopmostEnabled = Pin.IsChecked == true;
        Config.KeepAspectRatio = Ratio.IsChecked == true;
        Fit();
        _service.Save();
    }

    private void FitDesktop(object sender, SizeChangedEventArgs e) => Fit();
    private void Fit()
    {
        double w = Viewport.ActualWidth, h = Viewport.ActualHeight;
        Desktop.Width = Config.KeepAspectRatio ? Math.Min(w, h * 16 / 9) : w;
        Desktop.Height = Config.KeepAspectRatio ? Math.Min(h, w * 9 / 16) : h;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        Unlock();
        var bounds = RestoreBounds;
        if (!bounds.IsEmpty)
        {
            Config.WindowLeft = bounds.Left;
            Config.WindowTop = bounds.Top;
            Config.WindowWidth = bounds.Width;
            Config.WindowHeight = bounds.Height;
            _service.Save();
        }
        if (_closing) return;
        e.Cancel = true;
        Hide();
    }

    internal void CloseMonitor()
    {
        _closing = true;
        Close();
    }
}
