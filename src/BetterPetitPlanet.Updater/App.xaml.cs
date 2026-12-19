using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Localization;
using BetterPetitPlanet.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace BetterPetitPlanet.Updater;

public partial class App : Application
{
    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var paths = new AppPathResolver();
        ILocalizationService localization = new JSONLocalizationService(paths, () => null);
        UpdaterArguments arguments;
        try { arguments = UpdaterArguments.Parse(e.Args, paths); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            MessageBox.Show(localization.GetString("Updater.InvalidArguments"),
                localization.GetString("Updater.Title"), MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        var installation = new AppPathResolver(arguments.TargetDirectory);
        AppConfig config;
        try { config = new ConfigService(installation).Config; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Updater.ConfigReadFailed ErrorType={0}", error.GetType().Name);
            config = new();
        }
        localization = ResolveLocalization(paths, installation, config.General.UILanguage);
        Wpf.Ui.Appearance.ApplicationThemeManager.Apply(
            Wpf.Ui.Appearance.ApplicationTheme.Dark, Wpf.Ui.Controls.WindowBackdropType.None, updateAccent: false);

        var registrations = new ServiceCollection();
        registrations.AddSingleton(paths);
        registrations.AddBetterPetitPlanetIntegrations();
        _services = registrations.BuildServiceProvider();
        var client = _services.GetRequiredService<IHttpClientFactory>().CreateClient(IntegrationServices.UpdateHTTP);
        MainWindow = new MainWindow(paths, arguments, config.Update, localization, client);
        MainWindow.Show();
    }

    internal static ILocalizationService ResolveLocalization(AppPathResolver paths, AppPathResolver installation, string locale) =>
        new JSONLocalizationService(paths, () => locale,
            StringComparer.OrdinalIgnoreCase.Equals(paths.BaseDirectory, installation.BaseDirectory) ? null : installation);

    protected override void OnExit(ExitEventArgs e)
    {
        (MainWindow as MainWindow)?.Dispose();
        _services?.Dispose();
        base.OnExit(e);
    }
}
