using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.Process;

public sealed class GameWindowMonitor : IGameWindowMonitor
{
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromMilliseconds(500);
    private readonly IConfigService _configService;
    private readonly IGameWindowSource _windows;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private GameClientProfile? _lastProfile;
    private long _lastDiscovery;
    private WindowIdentity _window;

    public GameWindowMonitor(IConfigService configService)
        : this(configService, new WindowsGameWindowSource(), TimeProvider.System) { }

    internal GameWindowMonitor(IConfigService configService, IGameWindowSource windows, TimeProvider clock)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _windows = windows;
        _clock = clock;
    }

    public GameWindowSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var profile = _configService.Config.GetActiveClientProfile();
            long now = _clock.GetTimestamp();
            if (profile != _lastProfile || _clock.GetElapsedTime(_lastDiscovery, now) >= DiscoveryInterval ||
                (_window.Handle != 0 && !_windows.IsCurrent(_window)))
            {
                _window = Discover(profile);
                _lastProfile = profile;
                _lastDiscovery = now;
            }

            if (_window.Handle == 0 || !_windows.TryGetGeometry(_window.Handle, out var geometry))
            {
                return default;
            }

            bool foreground = _windows.GetForegroundRoot() == _window;
            return _windows.IsCurrent(_window)
                ? new GameWindowSnapshot(_window.Handle, _window.ProcessId, geometry.ClientScreenRect,
                    geometry.DPIScale, geometry.IsMinimized, foreground)
                : default;
        }
    }

    private WindowIdentity Discover(GameClientProfile profile)
    {
        WindowIdentity bestWindow = default;
        long bestArea = -1;
        foreach (var candidate in _windows.GetVisibleWindows())
        {
            if (!profile.MatchesWindow(candidate.ProcessName, candidate.Title) ||
                !_windows.TryGetGeometry(candidate.Identity.Handle, out var geometry))
            {
                continue;
            }

            var rect = geometry.ClientScreenRect;
            long area = (long)rect.Width * rect.Height;
            if (area > bestArea)
            {
                bestWindow = candidate.Identity;
                bestArea = area;
            }
        }
        return bestWindow;
    }
}

internal readonly record struct GameWindowCandidate(WindowIdentity Identity, string ProcessName, string Title);

internal interface IGameWindowSource
{
    IEnumerable<GameWindowCandidate> GetVisibleWindows();
    bool IsCurrent(WindowIdentity window);
    bool TryGetGeometry(nint window, out WindowGeometry geometry);
    WindowIdentity GetForegroundRoot();
}
