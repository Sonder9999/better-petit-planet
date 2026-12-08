using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using QRCoder;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.View.Windows;

public partial class MihoyoQrLoginWindow : FluentWindow
{
    private readonly IMihoyoQrLoginService _qrLoginService;
    private CancellationTokenSource? _sessionCts;
    private MihoyoQrLoginSession? _activeSession;

    public MihoyoQrLoginCompletionResult? CompletionResult { get; private set; }

    public MihoyoQrLoginWindow(IMihoyoQrLoginService qrLoginService)
    {
        _qrLoginService = qrLoginService ?? throw new ArgumentNullException(nameof(qrLoginService));
        InitializeComponent();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await StartNewQrSessionAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await StartNewQrSessionAsync();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        CancelSession();
        DialogResult = false;
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        CancelSession();
    }

    private async Task StartNewQrSessionAsync()
    {
        CancelSession();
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
            // 窗口关闭或用户刷新二维码触发取消
        }
        catch (Exception ex)
        {
            LoadingRing.Visibility = Visibility.Collapsed;
            BtnRefresh.IsEnabled = true;
            TxtStatus.Text = $"获取二维码失败：{ex.Message}";
        }
    }

    private void CancelSession()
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

    public WpfMihoyoQrLoginLauncher(IMihoyoQrLoginService qrLoginService)
    {
        _qrLoginService = qrLoginService ?? throw new ArgumentNullException(nameof(qrLoginService));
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
        var window = new MihoyoQrLoginWindow(_qrLoginService);
        if (app.MainWindow is { IsVisible: true } owner && !ReferenceEquals(owner, window))
        {
            window.Owner = owner;
        }

        return window.ShowDialog() == true;
    }
}
