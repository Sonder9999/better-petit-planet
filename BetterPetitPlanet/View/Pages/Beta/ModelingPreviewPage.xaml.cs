using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.Core.PetitMaker;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class ModelingPreviewPage : Page
{
    private static readonly Color WarmLightCanvasColor = Color.FromArgb(255, 0xFA, 0xF7, 0xEC);
    private static readonly Color DeepCocoaCanvasColor = Color.FromArgb(255, 0x23, 0x1F, 0x1C);

    private bool _webViewInitialized;
    private bool _initializing;

    public ModelingPreviewPageViewModel ViewModel { get; }

    public ModelingPreviewPage(ModelingPreviewPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        PetitMakerWebView.DefaultBackgroundColor = viewModel.IsDarkCanvas
            ? DeepCocoaCanvasColor
            : WarmLightCanvasColor;

        ViewModel.PickImportFilePath = ShowImportSaveDialog;
        ViewModel.PickExportFilePath = ShowExportSaveDialog;
        ViewModel.ReloadHostRequested += OnReloadHostRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelingPreviewPageViewModel.IsDarkCanvas))
        {
            PetitMakerWebView.DefaultBackgroundColor = ViewModel.IsDarkCanvas
                ? DeepCocoaCanvasColor
                : WarmLightCanvasColor;
        }
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var target = ViewModel.ResolveCurrentLaunchTarget();
        await EnsureWebViewAndNavigateAsync(target);
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.Bridge.Detach();
    }

    private async void OnReloadHostRequested(object? sender, PetitMakerLaunchTarget target)
    {
        await EnsureWebViewAndNavigateAsync(target);
    }

    private async Task EnsureWebViewAndNavigateAsync(PetitMakerLaunchTarget target)
    {
        if (target.Mode == PetitMakerHostLaunchMode.Unavailable || target.EntryUri is null)
            return;

        if (!PetitMakerHostConfiguration.TryDetectWebView2RuntimeVersion(out _))
        {
            ViewModel.ReportHostUnavailable(
                "缺少 WebView2",
                "未检测到 Microsoft Edge WebView2 Runtime，请安装 Evergreen Runtime 后点击重新检测");
            return;
        }

        if (_initializing)
            return;

        try
        {
            if (!_webViewInitialized)
            {
                _initializing = true;
                string userDataDir = Path.Combine(AppPathResolver.InstallRoot, "data", "webview2_petitmaker");
                Directory.CreateDirectory(userDataDir);

                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
                await PetitMakerWebView.EnsureCoreWebView2Async(env);

                var core = PetitMakerWebView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.NavigationCompleted += OnCoreNavigationCompleted;

                _webViewInitialized = true;
            }

            var coreWebView = PetitMakerWebView.CoreWebView2;
            ApplyVirtualHostMappings(coreWebView, target);

            if (!ViewModel.Bridge.IsAttached)
                ViewModel.Bridge.Attach(coreWebView);

            coreWebView.Navigate(target.EntryUri.AbsoluteUri);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ViewModel.ReportHostUnavailable(
                "缺少 WebView2",
                "未检测到 Microsoft Edge WebView2 Runtime，请安装 Evergreen Runtime 后重试");
        }
        catch (Exception ex)
        {
            ViewModel.ReportHostUnavailable(
                "宿主异常",
                $"WebView2 初始化失败：{ex.Message}");
        }
        finally
        {
            _initializing = false;
        }
    }

    private static void ApplyVirtualHostMappings(CoreWebView2 core, PetitMakerLaunchTarget target)
    {
        if (!string.IsNullOrWhiteSpace(target.DistDirectory) && Directory.Exists(target.DistDirectory))
        {
            core.SetVirtualHostNameToFolderMapping(
                PetitMakerHostConfiguration.AppVirtualHostName,
                target.DistDirectory,
                CoreWebView2HostResourceAccessKind.Allow);
        }

        if (target.HasAssetsDirectory && !string.IsNullOrWhiteSpace(target.AssetsDirectory) && Directory.Exists(target.AssetsDirectory))
        {
            core.SetVirtualHostNameToFolderMapping(
                PetitMakerHostConfiguration.AssetsVirtualHostName,
                target.AssetsDirectory,
                CoreWebView2HostResourceAccessKind.Allow);
        }
    }

    private void OnCoreNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
            return;

        string hint = ViewModel.PreferDevServer
            ? $"无法连接开发服务 ({PetitMakerHostConfiguration.DefaultDevServerUrl})，请确认已运行 npm run dev:lite"
            : $"页面加载失败 ({e.WebErrorStatus})，请检查 data/petitmaker-dist/ 产物完整性";

        Dispatcher.Invoke(() => ViewModel.ReportHostUnavailable("加载失败", hint));
    }

    private void OnOpenDistDirectoryClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string distDir = ViewModel.AssetResolver.GetDistDirectory();
            Directory.CreateDirectory(distDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = distDir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"无法打开目录：{ex.Message}";
        }
    }

    private static string? ShowImportSaveDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 PetitMaker v3 存档",
            Filter = "PetitMaker 存档 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static string? ShowExportSaveDialog(string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出 PetitMaker v3 存档",
            Filter = "PetitMaker 存档 (*.json)|*.json",
            FileName = defaultFileName,
            DefaultExt = ".json",
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
