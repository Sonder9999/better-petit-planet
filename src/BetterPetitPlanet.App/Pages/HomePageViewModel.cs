using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Integrations.Web;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class HomePageViewModel(UILocalization text, AppLifetime lifetime, IConfigService config,
    OfficialCoverService covers) : PageViewModel(text, lifetime)
{
    private string? _decodedBackgroundPath;
    [ObservableProperty] private BitmapSource? _localBackground;
    [ObservableProperty] private string? _officialVideoLocalPath;
    [ObservableProperty] private string _officialBackgroundURL = new OfficialCoverVisuals().BackgroundURL;
    [ObservableProperty] private bool _isHoYoPlayBackground;
    [ObservableProperty] private bool _isDynamicBackgroundEnabled;

    public string OfficialForegroundURL { get; } = new OfficialCoverVisuals().ForegroundURL;
    public string OfficialStarrySkyURL { get; } = new OfficialCoverVisuals().StarrySkyURL;

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        IsDynamicBackgroundEnabled = config.Config.General.EnableHomeDynamicBackground;
        await ShowCoverAsync(covers.GetCachedVisuals(), token);
        var dispatcher = Application.Current.Dispatcher;
        var visuals = await covers.FetchLatestCoverVisualsAsync(token, IsDynamicBackgroundEnabled,
            poster => dispatcher.InvokeAsync(() => ShowCoverAsync(poster, token), System.Windows.Threading.DispatcherPriority.Normal, token).Task.Unwrap());
        await ShowCoverAsync(visuals, token);
    }

    private async Task ShowCoverAsync(OfficialCoverVisuals visuals, CancellationToken token)
    {
        BitmapSource? image = null;
        if (visuals.LocalBackgroundPath is { } path)
        {
            try
            {
                image = path == _decodedBackgroundPath && LocalBackground is { } decoded
                    ? decoded : await Task.Run(() => RemoteImageLoader.Decode(path, 1600), token);
            }
            catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException)
            {
                Trace.TraceWarning("HoYoPlay poster decoding failed: {0}", error.GetType().Name);
            }
        }
        token.ThrowIfCancellationRequested();
        OfficialBackgroundURL = image is null ? visuals.BackgroundURL : "";
        LocalBackground = image;
        _decodedBackgroundPath = image is null ? null : visuals.LocalBackgroundPath;
        IsHoYoPlayBackground = visuals.IsHoYoPlayBackground;
        OfficialVideoLocalPath = visuals.LocalVideoPath;
    }
}
