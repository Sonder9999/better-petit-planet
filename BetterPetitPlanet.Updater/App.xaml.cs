using System.Windows;
using System.Windows.Threading;

namespace BetterPetitPlanet.Updater;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = UpdaterArguments.Parse(e.Args);
        var window = new MainWindow(options);
        MainWindow = window;
        window.Show();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"安装/更新器发生异常：{e.Exception.Message}",
            "BetterPetitPlanet 安装与更新器",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        Current?.Shutdown(1);
    }
}
