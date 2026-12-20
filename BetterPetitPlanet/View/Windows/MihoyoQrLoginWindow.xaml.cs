using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using Microsoft.Web.WebView2.Core;
using QRCoder;
using Wpf.Ui.Controls;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.View.Windows;

public partial class MihoyoQrLoginWindow : FluentWindow
{
    private const string MarketLoginPageUrl =
        "https://act.mihoyo.com/planet/event/e20261204market-r3pqf8/index.html?game_biz=hyg_cn&mhy_presentation_style=fullscreen&mhy_auth_required=true";

    private readonly IMihoyoQrLoginService _qrLoginService;
    private readonly IMihoyoCookieStore _cookieStore;

    private CancellationTokenSource? _sessionCts;
    private MihoyoQrLoginSession? _activeSession;

    private bool _webViewInitialized;
    private bool _webViewInitializing;
    private bool _webLoginCompleted;
    private DispatcherTimer? _webCookiePollTimer;

    public MihoyoQrLoginCompletionResult? CompletionResult { get; private set; }

    public MihoyoQrLoginWindow(
        IMihoyoQrLoginService qrLoginService,
        IMihoyoCookieStore cookieStore)
    {
        _qrLoginService = qrLoginService ?? throw new ArgumentNullException(nameof(qrLoginService));
        _cookieStore = cookieStore ?? throw new ArgumentNullException(nameof(cookieStore));
        InitializeComponent();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await StartNewQrSessionAsync();
    }

    private async void OnLoginModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        bool isQrMode = TabQrLogin.IsChecked == true;
        PanelQrLogin.Visibility = isQrMode ? Visibility.Visible : Visibility.Collapsed;
        PanelWebLogin.Visibility = isQrMode ? Visibility.Collapsed : Visibility.Visible;
        BtnRefresh.Visibility = isQrMode ? Visibility.Visible : Visibility.Collapsed;
        BtnExtractWebCookie.Visibility = isQrMode ? Visibility.Collapsed : Visibility.Visible;

        if (isQrMode)
        {
            StopWebCookiePolling();
            if (_activeSession is null)
            {
                await StartNewQrSessionAsync();
            }
        }
        else
        {
            CancelQrSession();
            await EnsureWebViewLoginStartedAsync();
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await StartNewQrSessionAsync();
    }

    private async void OnExtractWebCookieClick(object sender, RoutedEventArgs e)
    {
        await TryCaptureWebViewCookiesAsync(showFeedbackOnMissing: true);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        CleanupAll();
        DialogResult = false;
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        CleanupAll();
    }

    private async Task StartNewQrSessionAsync()
    {
        CancelQrSession();
        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        CancellationToken ct = cts.Token;

        BtnRefresh.IsEnabled = false;
        LoadingRing.Visibility = Visibility.Visible;
        QrImage.Source = null;
        TxtStatus.Text = "正在获取登录二维码...";

        try
        {
            var session = await _qrLoginService.CreateSessionAsync(ct);
            _activeSession = session;

            QrImage.Source = RenderQrBitmap(session.QrUrl);
            LoadingRing.Visibility = Visibility.Collapsed;
            BtnRefresh.IsEnabled = true;
            TxtStatus.Text = "请使用米游社 App 扫一扫登录";

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1500, ct);

                var poll = await _qrLoginService.PollStatusAsync(session, ct);
                switch (poll.State)
                {
                    case MihoyoQrLoginState.Created:
                        TxtStatus.Text = "请使用米游社 App 扫一扫登录";
                        break;

                    case MihoyoQrLoginState.Scanned:
                        TxtStatus.Text = "已扫码，请在手机上点击确认登录...";
                        break;

                    case MihoyoQrLoginState.Confirmed:
                        BtnRefresh.IsEnabled = false;
                        TxtStatus.Text = "已确认，正在绑定星布谷地角色并保存 Cookie...";
                        var completion = await _qrLoginService.CompleteLoginAsync(session, ct);
                        CompletionResult = completion;
                        if (completion.Success)
                        {
                            TxtStatus.Text = string.IsNullOrWhiteSpace(completion.Nickname)
                                ? "登录成功，正在返回市集..."
                                : $"登录成功（{completion.Nickname}），正在返回市集...";
                            DialogResult = true;
                            Close();
                            return;
                        }

                        TxtStatus.Text = completion.ErrorMessage ?? "登录收尾失败，请点击刷新二维码重试";
                        BtnRefresh.IsEnabled = true;
                        return;

                    case MihoyoQrLoginState.Expired:
                        TxtStatus.Text = "二维码已过期，请点击左下角「刷新二维码」";
                        BtnRefresh.IsEnabled = true;
                        return;

                    case MihoyoQrLoginState.Error:
                        TxtStatus.Text = $"查询状态异常：{poll.Message ?? "未知错误"}";
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭、切换模式或刷新二维码触发取消
        }
        catch (Exception ex)
        {
            LoadingRing.Visibility = Visibility.Collapsed;
            BtnRefresh.IsEnabled = true;
            TxtStatus.Text = $"获取二维码失败：{ex.Message}";
        }
    }

    private async Task EnsureWebViewLoginStartedAsync()
    {
        if (_webViewInitialized)
        {
            StartWebCookiePolling();
            return;
        }

        if (_webViewInitializing) return;
        _webViewInitializing = true;
        WebLoadingOverlay.Visibility = Visibility.Visible;
        TxtWebLoading.Text = "正在初始化米游社登录页面...";

        try
        {
            string userDataFolder = Path.Combine(AppPathResolver.InstallRoot, "data", "cache", "webview2-login");
            Directory.CreateDirectory(userDataFolder);

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder);
            await LoginWebView.EnsureCoreWebView2Async(env);

            // 清除旧的过期 Cookie，避免未重新登录就误读旧缓存
            LoginWebView.CoreWebView2.CookieManager.DeleteAllCookies();
            LoginWebView.CoreWebView2.NavigationCompleted += (_, _) =>
            {
                WebLoadingOverlay.Visibility = Visibility.Collapsed;
            };

            LoginWebView.CoreWebView2.Navigate(MarketLoginPageUrl);
            _webViewInitialized = true;
            StartWebCookiePolling();
        }
        catch (Exception ex)
        {
            TxtWebLoading.Text = $"内置浏览器初始化失败：{ex.Message}\n请切换回「扫码登录」模式。";
        }
        finally
        {
            _webViewInitializing = false;
        }
    }

    private void StartWebCookiePolling()
    {
        if (_webCookiePollTimer is null)
        {
            _webCookiePollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            _webCookiePollTimer.Tick += async (_, _) => await TryCaptureWebViewCookiesAsync(showFeedbackOnMissing: false);
        }

        _webCookiePollTimer.Start();
    }

    private void StopWebCookiePolling()
    {
        _webCookiePollTimer?.Stop();
    }

    private async Task TryCaptureWebViewCookiesAsync(bool showFeedbackOnMissing)
    {
        if (_webLoginCompleted || !_webViewInitialized || LoginWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var manager = LoginWebView.CoreWebView2.CookieManager;
            var actCookies = await manager.GetCookiesAsync("https://act.mihoyo.com");
            var apiCookies = await manager.GetCookiesAsync("https://api-takumi.mihoyo.com");
            var passportCookies = await manager.GetCookiesAsync("https://passport-api.mihoyo.com");

            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var list in new[] { passportCookies, apiCookies, actCookies })
            {
                foreach (var c in list)
                {
                    if (!string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Value))
                    {
                        merged[c.Name.Trim()] = c.Value.Trim();
                    }
                }
            }

            bool hasMarketToken = merged.ContainsKey("e_hyg_token");
            bool hasPassportToken = merged.ContainsKey("cookie_token_v2") || merged.ContainsKey("ltoken_v2");

            if (!hasMarketToken && !(showFeedbackOnMissing && hasPassportToken))
            {
                if (showFeedbackOnMissing)
                {
                    TxtWebStatus.Text = "尚未检测到有效登录态，请先在上方完成账号登录并等待页面加载完成。";
                }

                return;
            }

            _webLoginCompleted = true;
            StopWebCookiePolling();
            TxtWebStatus.Text = "已检测到登录态，正在保存 Cookie 到 data/mihoyo_cookies.json...";

            string savedPath = await _cookieStore.SaveCookiesAsync(merged);
            CompletionResult = new MihoyoQrLoginCompletionResult(
                true,
                SavedCookiePath: savedPath,
                CookieCount: merged.Count);

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _webLoginCompleted = false;
            if (showFeedbackOnMissing)
            {
                TxtWebStatus.Text = $"提取 Cookie 失败：{ex.Message}";
            }
        }
    }

    private void CleanupAll()
    {
        CancelQrSession();
        StopWebCookiePolling();
    }

    private void CancelQrSession()
    {
        try
        {
            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
        }
        catch
        {
            // Ignore cancellation cleanup errors
        }
        finally
        {
            _sessionCts = null;
        }

        try
        {
            _activeSession?.Dispose();
        }
        catch
        {
            // Ignore session disposal errors
        }
        finally
        {
            _activeSession = null;
        }
    }

    private static BitmapImage RenderQrBitmap(string url)
    {
        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var pngQr = new PngByteQRCode(qrData);
        byte[] bytes = pngQr.GetGraphic(8);

        using var ms = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = ms;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}

public sealed class WpfMihoyoQrLoginLauncher : IMihoyoQrLoginLauncher
{
    private readonly IMihoyoQrLoginService _qrLoginService;
    private readonly IMihoyoCookieStore _cookieStore;

    public WpfMihoyoQrLoginLauncher(
        IMihoyoQrLoginService qrLoginService,
        IMihoyoCookieStore cookieStore)
    {
        _qrLoginService = qrLoginService ?? throw new ArgumentNullException(nameof(qrLoginService));
        _cookieStore = cookieStore ?? throw new ArgumentNullException(nameof(cookieStore));
    }

    public Task<bool> ShowQrLoginDialogAsync()
    {
        var app = Application.Current;
        if (app?.Dispatcher is null)
        {
            return Task.FromResult(false);
        }

        if (app.Dispatcher.CheckAccess())
        {
            return Task.FromResult(ShowDialogCore(app));
        }

        return app.Dispatcher.InvokeAsync(() => ShowDialogCore(app)).Task;
    }

    private bool ShowDialogCore(Application app)
    {
        var window = new MihoyoQrLoginWindow(_qrLoginService, _cookieStore);
        if (app.MainWindow is { IsVisible: true } owner && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
        }

        return window.ShowDialog() == true;
    }
}
