using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Skins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

public sealed class AutoInstrumentGPUOverlayBackend : IAutoInstrumentGPUOverlayBackend
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly Func<GPUInstrumentRenderer, TimeProvider, GPUOverlayHost> _createHost;
    private GPUOverlayHost? _host;
    private GPUInstrumentRenderer? _renderer;
    private Exception? _failure;
    private GPUOverlayStatistics _statistics = new(0, 0, 0, 0, 0, 0);
    private bool _stopping;
    private bool _disposed;

    public AutoInstrumentGPUOverlayBackend(TimeProvider clock)
        : this(clock, static (renderer, timeProvider) => new GPUOverlayHost(renderer, timeProvider))
    {
    }

    internal AutoInstrumentGPUOverlayBackend(TimeProvider clock,
        Func<GPUInstrumentRenderer, TimeProvider, GPUOverlayHost> createHost)
    {
        _clock = clock;
        _createHost = createHost;
    }

    public Exception? Failure
    {
        get { lock (_gate) return _host?.Failure ?? _failure; }
    }

    public GPUOverlayStatistics Statistics
    {
        get { lock (_gate) return _host?.Statistics ?? _statistics; }
    }

    public void Publish(InstrumentRenderSnapshot snapshot, InstrumentSkin skin, ReadOnlySpan<InstrumentHitEvent> hits)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReleaseStoppedHost();
            if (_stopping)
                return;

            bool visible = snapshot.Window.CanCapture && snapshot.Session.InstrumentId is not null &&
                snapshot.Session.Phase is AutoInstrumentPlaybackPhase.Playing or AutoInstrumentPlaybackPhase.Paused;
            if (!visible)
            {
                _host?.Update(default, contentChanged: false);
                return;
            }

            if (_host is null)
            {
                _failure = null;
                var renderer = new GPUInstrumentRenderer(_clock);
                _host = _createHost(renderer, _clock);
                _renderer = renderer;
            }

            bool changed = _renderer!.Publish(snapshot, skin, hits);
            _host.Update(snapshot.Window, changed);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_stopping && _host is { } host)
            {
                _stopping = true;
                host.Dispose();
            }
            ReleaseStoppedHost();
        }
    }

    private void ReleaseStoppedHost()
    {
        if (!_stopping || _host is not { HasExited: true } host)
            return;

        _failure = host.Failure;
        _statistics = host.Statistics;
        _renderer = null;
        _host = null;
        _stopping = false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Stop();
        }
    }
}

public static class AutoInstrumentGPUOverlayServices
{
    public static IServiceCollection AddBetterPetitPlanetAutoInstrumentGPUOverlay(this IServiceCollection services)
    {
        services.AddBetterPetitPlanetAutoInstrument();
        services.TryAddSingleton<IAutoInstrumentGPUOverlayBackend, AutoInstrumentGPUOverlayBackend>();
        return services;
    }
}
