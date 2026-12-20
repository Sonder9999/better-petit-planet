using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Integrations.Update;

namespace BetterPetitPlanet.App.Infrastructure;

public sealed partial class ShellUpdates(UILocalization text, AppLifetime lifetime, AppPathResolver paths,
    IConfigService config, UpdateMonitor monitor) : PageViewModel(text, lifetime)
{
    private CancellationTokenSource? _background;
    private UpdateNotification? _notification;
    private ReleaseNotice? Notice => _notification?.Notices.FirstOrDefault();
    private bool ShowUpdate => _notification?.ShowAppUpdate == true;

    public static string CurrentVersion { get; } =
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(App).Assembly.GetName().Version!.ToString(3);

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(InstallCommand)), NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    private bool _ready;

    public event EventHandler? ExitForUpdateRequested;
    public string SettingsStatus => IsBusy ? Text.Get("Updater.Checking")
        : !string.IsNullOrWhiteSpace(StatusMessage) ? StatusMessage
        : HasAppUpdate ? UpdateTitle : Text.Get("UI.Update.NotChecked");
    public bool IsUpdatesEnabled => config.Config.Update.Enabled;
    public bool HasNotification => IsUpdatesEnabled && (ShowUpdate || Notice is not null);
    public bool CanSkipUpdate => ShowUpdate && _notification?.Manifest?.Mandatory == false;
    public bool HasNotice => Notice is not null;
    public bool HasNoticeURL => Uri.TryCreate(Notice?.URL, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0;
    public string UpdateTitle => ShowUpdate
        ? Text.Get(_notification?.Manifest?.Mandatory == true ? "UI.Update.Mandatory" : "UI.Update.Version",
            ("version", _notification?.Manifest?.Version)) : "";
    public string NoticeTitle => Notice is { } notice
        ? SelectLocalized(notice.Title) ?? (notice.TitleKey is { } key && Text.Get(key) != key
            ? Text.Get(key) : Text.Get("UI.Update.Notice")) : "";
    public string NoticeBody => Notice?.Body is { } body ? body.ValueKind switch
    {
        JsonValueKind.String => body.GetString() ?? "",
        JsonValueKind.Object => SelectLocalized(body.EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString()!)) ?? "",
        _ => ""
    } : "";

    internal void Start()
    {
        if (!config.Config.Update.Enabled)
        {
            Ready = false;
            return;
        }
        Ready = true;
        RestartBackground();
    }

    internal void StartupFailed(Exception error) => ReportFailure("UI.Update.StartupFailed", error);

    internal void RestartBackground()
    {
        _background?.Cancel();
        _background = null;
        if (!config.Config.Update.Enabled || !Ready || Lifetime.Token.IsCancellationRequested || !config.Config.Update.BackgroundChecksEnabled)
            return;
        var source = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        _background = source;
        _ = Lifetime.TrackAsync(MonitorAsync(source));
    }

    private async Task MonitorAsync(CancellationTokenSource source)
    {
        string channel = config.Config.Update.Channel;
        try
        {
            var progress = new Progress<UpdateNotification>(notification =>
            {
                if (ReferenceEquals(_background, source) && !source.IsCancellationRequested &&
                    config.Config.Update.Channel == channel)
                    Show(notification);
            });
            await monitor.RunAsync(CurrentVersion, progress, source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) { ReportFailure("UI.Update.CheckFailed", error); }
        finally
        {
            if (ReferenceEquals(_background, source))
                _background = null;
            source.Dispose();
        }
    }

    internal void ChangeChannel()
    {
        _notification = null;
        RefreshText();
        RestartBackground();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(StatusMessage) or nameof(IsBusy))
            OnPropertyChanged(nameof(SettingsStatus));
    }

    [RelayCommand(CanExecute = nameof(Ready))]
    private Task CheckAsync() => !config.Config.Update.Enabled ? Task.CompletedTask : RunAsync(async token =>
    {
        string channel = config.Config.Update.Channel;
        var result = await monitor.CheckAsync(CurrentVersion, token);
        if (config.Config.Update.Channel != channel)
            return;
        Show(result);
        SetStatus(result.LocalizationKey ?? $"UI.Update.Check.{result.Status}");
    }, "UI.Update.CheckFailed");

    [RelayCommand(CanExecute = nameof(Ready))]
    private void Install()
    {
        if (Lifetime.Token.IsCancellationRequested)
            return;
        if (!TryChange(() =>
        {
            var request = new ProcessStartInfo(UpdateStartup.ResolveUpdaterPath(paths))
            {
                WorkingDirectory = paths.BaseDirectory,
                UseShellExecute = false
            };
            foreach (string argument in new[] { "--update", "--target", paths.BaseDirectory, "--pid",
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--launch",
                "--channel", config.Config.Update.Channel })
                request.ArgumentList.Add(argument);
            using var process = Process.Start(request) ?? throw new IOException("Update.LaunchFailed");
        }, "Update.LaunchFailed"))
            return;

        Ready = false;
        ExitForUpdateRequested?.Invoke(this, EventArgs.Empty);
    }

    public bool LaunchUninstaller()
    {
        if (Lifetime.Token.IsCancellationRequested)
            return false;
        string updaterPath = UpdateStartup.ResolveUpdaterPath(paths);
        if (!File.Exists(updaterPath))
            return false;

        var request = new ProcessStartInfo(updaterPath)
        {
            WorkingDirectory = paths.BaseDirectory,
            UseShellExecute = false
        };
        request.ArgumentList.Add("--uninstall");
        request.ArgumentList.Add("--target");
        request.ArgumentList.Add(paths.BaseDirectory);
        request.ArgumentList.Add("--pid");
        request.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var process = Process.Start(request) ?? throw new IOException("Update.LaunchFailed");

        Ready = false;
        ExitForUpdateRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    [RelayCommand]
    private void SkipUpdate()
    {
        if (!CanSkipUpdate || _notification?.Manifest is not { } manifest)
            return;
        if (TryChange(() => monitor.SkipVersion(manifest.Channel, manifest.Version)))
            Show(_notification with { ShowAppUpdate = false });
    }

    [RelayCommand]
    private void DismissNotice()
    {
        if (Notice is not { } notice || _notification is not { } notification)
            return;
        if (TryChange(() => monitor.DismissNotice(notice.Id)))
            Show(notification with { Notices = notification.Notices.Skip(1).ToArray() });
    }

    [RelayCommand]
    private void OpenNotice() => TryChange(() => ShellLinks.OpenURL(Notice?.URL));

    private void Show(UpdateNotification notification)
    {
        _notification = notification;
        if (notification.DataPackApplied)
            Text.Refresh();
        else
            RefreshText();
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(HasNotification), nameof(CanSkipUpdate), nameof(HasNotice), nameof(HasNoticeURL),
            nameof(UpdateTitle), nameof(NoticeTitle), nameof(NoticeBody), nameof(HasAppUpdate), nameof(SettingsStatus));
    }

    public bool HasAppUpdate => ShowUpdate;

    private string? SelectLocalized(IReadOnlyDictionary<string, string>? values)
    {
        if (values is null)
            return null;
        for (var culture = Text.Culture; culture.Name.Length != 0; culture = culture.Parent)
            if (values.TryGetValue(culture.Name, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return new[] { values.GetValueOrDefault("zh-Hans"), values.GetValueOrDefault("en-US") }
            .Concat(values.Values).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }
}
