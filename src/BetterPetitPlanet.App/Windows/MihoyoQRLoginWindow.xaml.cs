using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Mihoyo;
using QRCoder;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.App.Windows;

public partial class MihoyoQRLoginWindow : FluentWindow
{
    private readonly IMihoyoQRLoginService _qrLoginService;
    private readonly UILocalization _text;
    private CancellationTokenSource? _sessionCts;
    private MihoyoQRLoginSession? _activeSession;

    public MihoyoQRLoginCompletionResult? CompletionResult { get; private set; }

    public MihoyoQRLoginWindow(IMihoyoQRLoginService qrLoginService, UILocalization text)
    {
        _qrLoginService = qrLoginService ?? throw new ArgumentNullException(nameof(qrLoginService));
        _text = text;
        InitializeComponent();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await StartNewQRSessionAsync();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await StartNewQRSessionAsync();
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

    private async Task StartNewQRSessionAsync()
    {
        CancelSession();
        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        var ct = cts.Token;

        BtnRefresh.IsEnabled = false;
        LoadingRing.Visibility = Visibility.Visible;
        QRImage.Source = null;
        TxtStatus.Text = _text.Get("UI.Market.QR.Loading");

        try
        {
            var session = await _qrLoginService.CreateSessionAsync(ct);
            _activeSession = session;

            QRImage.Source = RenderQRBitmap(session.QRURL);
            LoadingRing.Visibility = Visibility.Collapsed;
            BtnRefresh.IsEnabled = true;
            TxtStatus.Text = _text.Get("UI.Market.QR.ScanPrompt");

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1500, ct);
                var poll = await _qrLoginService.PollStatusAsync(session, ct);
                switch (poll.State)
                {
                    case MihoyoQRLoginState.Created:
                        break;
                    case MihoyoQRLoginState.Scanned:
                        TxtStatus.Text = _text.Get("UI.Market.QR.AwaitingConfirmation");
                        break;
                    case MihoyoQRLoginState.Confirmed:
                        TxtStatus.Text = _text.Get("UI.Market.QR.Linking");
                        BtnRefresh.IsEnabled = false;
                        CompletionResult = await _qrLoginService.CompleteLoginAsync(session, ct);
                        if (CompletionResult.Success)
                        {
                            TxtStatus.Text = _text.Get("UI.Market.QR.SignedIn", ("nickname", CompletionResult.Nickname), ("uid", CompletionResult.GameUid));
                            await Task.Delay(500, ct);
                            DialogResult = true;
                            Close();
                        }
                        else
                        {
                            TxtStatus.Text = _text.Get("UI.Market.QR.SignInFailed", ("message", CompletionResult.ErrorMessage));
                            BtnRefresh.IsEnabled = true;
                        }
                        return;
                    case MihoyoQRLoginState.Expired:
                        TxtStatus.Text = _text.Get("UI.Market.QR.RefreshExpired");
                        return;
                    case MihoyoQRLoginState.Error:
                        TxtStatus.Text = string.IsNullOrWhiteSpace(poll.Message)
                            ? _text.Get("UI.Market.QR.PollFailed")
                            : poll.Message;
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LoadingRing.Visibility = Visibility.Collapsed;
            BtnRefresh.IsEnabled = true;
            TxtStatus.Text = _text.Get("UI.Market.QR.LoadFailed", ("message", ex.Message));
        }
    }

    private void CancelSession()
    {
        if (_sessionCts is not null)
        {
            try { _sessionCts.Cancel(); } catch { }
            _sessionCts.Dispose();
            _sessionCts = null;
        }
        _activeSession?.Dispose();
        _activeSession = null;
    }

    private static BitmapImage RenderQRBitmap(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        var png = new PngByteQRCode(data);
        byte[] bytes = png.GetGraphic(10);

        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
