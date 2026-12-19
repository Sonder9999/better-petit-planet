using System.Diagnostics;

namespace BetterPetitPlanet.App.Infrastructure;

public sealed class AppLifetime : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<Task> _pending = [];
    public CancellationToken Token => _stop.Token;

    // Work is registered and drained on the shell dispatcher.
    public async Task TrackAsync(Task work)
    {
        _pending.Add(work);
        try { await work; }
        finally { _pending.Remove(work); }
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        try { await Task.WhenAll(_pending.ToArray()); }
        catch (Exception error) { Trace.TraceWarning("UI.ShutdownWork ErrorType={0}", error.GetType().Name); }
    }

    public void Dispose() => _stop.Dispose();
}
