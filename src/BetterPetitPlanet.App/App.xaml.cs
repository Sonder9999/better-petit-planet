using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.App.Converters;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Integrations.Update;
using Microsoft.Extensions.DependencyInjection;

namespace BetterPetitPlanet.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private Task? _closing;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var paths = new AppPathResolver();
        UILocalization? text = null;
        try
        {
            _services = new ServiceCollection().AddBetterPetitPlanetApp(paths).BuildServiceProvider(
                new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            _ = _services.GetRequiredService<RuntimeLog>();
            RemoteImageHelper.DefaultLoader = _services.GetRequiredService<RemoteImageLoader>();
            text = _services.GetRequiredService<UILocalization>();
            text.Attach(this);
            AppTheme.Apply(this, _services.GetRequiredService<IConfigService>().Config.General.UITheme);

            var shell = _services.GetRequiredService<MainWindow>();
            _ = _services.GetRequiredService<LiveOverlayCoordinator>();
            MainWindow = shell;
            shell.CloseRequested += (_, _) => _ = CloseAsync();
            shell.Show();
            await Dispatcher.InvokeAsync(shell.OpenHome, DispatcherPriority.Loaded);
            if (_closing is not null)
                return;

            _services.GetRequiredService<Pages.HomePageViewModel>().StartInitialCaptureOnce();
            var lifetime = _services.GetRequiredService<AppLifetime>();
            var updates = _services.GetRequiredService<ShellUpdates>();
            updates.ExitForUpdateRequested += (_, _) => _ = CloseAsync();
            await lifetime.TrackAsync(CompleteStartupAsync(paths, e.Args, updates, lifetime.Token));
        }
        catch (Exception error)
        {
            Trace.TraceError("UI.StartupFailed ErrorType={0} HResult={1:x8}\n{2}", error.GetType().Name, error.HResult, error);
            try
            {
                var logDir = Path.Combine(paths.DataDirectory, "logs");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(Path.Combine(logDir, "startup-error.log"),
                    $"[{DateTimeOffset.Now:O}] {error}\n\n");
            }
            catch
            {
                // Best-effort diagnostic log only.
            }
            var fallback = new Core.Localization.JSONLocalizationService(paths, () => "zh-Hans");
            MessageBox.Show(text?.Get("UI.Error.Startup") ?? fallback.GetString("UI.Error.Startup"),
                text?.Get("UI.AppTitle") ?? fallback.GetString("UI.AppTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            await CloseAsync(1);
        }
    }

    internal static async Task CompleteStartupAsync(AppPathResolver paths, string[] arguments, ShellUpdates updates,
        CancellationToken token)
    {
        try
        {
            await UpdateStartup.CompleteStartupAsync(paths, arguments, token);
            if (!token.IsCancellationRequested)
                updates.Start();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            updates.StartupFailed(error);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (e.Cancel)
            return;

        var closing = CloseAsync();
        if (closing.IsCompleted)
            return;

        var frame = new DispatcherFrame();
        _ = closing.ContinueWith(_ => frame.Continue = false, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
    }

    private Task CloseAsync(int exitCode = 0) => _closing ??= CloseCoreAsync(exitCode);

    private async Task CloseCoreAsync(int exitCode)
    {
        await Dispatcher.Yield(DispatcherPriority.Background);
        try
        {
            if (MainWindow is MainWindow shell)
                shell.PrepareToClose();
            if (_services is not null)
                await StopServicesAsync(_services);
        }
        catch (Exception error)
        {
            Trace.TraceError("UI.ShutdownFailed ErrorType={0} HResult={1:x8}", error.GetType().Name, error.HResult);
            exitCode = 1;
        }
        finally
        {
            AppTheme.Detach();
            Shutdown(exitCode);
        }
    }

    internal static async Task StopServicesAsync(ServiceProvider services)
    {
        try
        {
            services.GetRequiredService<IInputArbiter>().FreezeAdmission();
            await Task.WhenAll(services.GetRequiredService<AppLifetime>().StopAsync(),
                services.GetRequiredService<IAutomationHost>().ShutdownAsync().AsTask(),
                services.GetRequiredService<AutoInstrumentSessionCoordinator>().StopAsync());
        }
        finally
        {
            await services.DisposeAsync();
        }
    }
}
