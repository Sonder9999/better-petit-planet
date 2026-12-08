using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.ViewModel.Pages;
using BetterPetitPlanet.ViewModel.Windows;
using Serilog;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.View.Windows;

public partial class MusicSettingsWindow : FluentWindow
{
    private readonly MusicOverlaySettingsViewModel _overlayViewModel;
    private bool _initialized;
    private bool _isClosing;
    private bool _readyToClose;

    public MusicOverlaySettingsViewModel OverlayViewModel => _overlayViewModel;

    public MusicSettingsWindow(MusicPageViewModel viewModel, MusicOverlaySettingsViewModel? overlayViewModel = null)
    {
        var sw = Stopwatch.StartNew();

        InitializeComponent();
        Log.Debug("MusicSettingsWindow InitializeComponent: {Ms}ms", sw.ElapsedMilliseconds);

        DataContext = viewModel;
        Log.Debug("MusicSettingsWindow DataContext: {Ms}ms", sw.ElapsedMilliseconds);

        _overlayViewModel = overlayViewModel ?? new MusicOverlaySettingsViewModel(
            App.GetService<IConfigService>(),
            App.GetService<MusicOverlayPresenter>());
        Log.Debug("MusicSettingsWindow overlay VM ctor: {Ms}ms", sw.ElapsedMilliseconds);

        OverlaySettingsControl.ViewModel = _overlayViewModel;
        Log.Debug("MusicSettingsWindow OverlaySettingsControl: {Ms}ms", sw.ElapsedMilliseconds);

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await _overlayViewModel.InitializeAsync();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "初始化 Overlay 设置失败");
            }
        }), DispatcherPriority.Background);
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        // 1. 保存已经完成，放行真正的关闭
        if (_readyToClose)
        {
            return;
        }

        // 2. 保存未完成，阻止关闭
        e.Cancel = true;

        // 3. 已经在保存中，忽略重复点击
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;

        try
        {
            await _overlayViewModel.FlushAutoSaveAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "关闭前自动保存失败");
        }
        finally
        {
            // 4. 标记可关闭，并把 Close 推迟到当前 Closing 调用栈之外，
            //    否则 await 同步完成时 Close() 会在 e.Cancel = true 生效前触发第二次 Closing。
            _readyToClose = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { Close(); }
                catch (Exception ex) { Log.Warning(ex, "关闭窗口失败"); }
            }), DispatcherPriority.Normal);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Loaded -= OnLoaded;
        Closing -= OnClosing;
        Closed -= OnClosed;
        _overlayViewModel.Dispose();
    }
}