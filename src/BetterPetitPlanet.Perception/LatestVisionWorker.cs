namespace BetterPetitPlanet.Perception;

/// <summary>Runs one inference at a time and holds at most one newer request while it runs.</summary>
internal sealed class LatestVisionWorker
{
    private readonly object _gate = new();
    private WorkItem? _pending;
    private bool _running;
    private long _latestSequence = -1;

    public Task<T> Run<T>(long sequence, Func<T> run, T dropped)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (sequence < _latestSequence)
                return Task.FromResult(dropped);

            _latestSequence = sequence;
            _pending?.Drop();
            _pending = new WorkItem(() =>
            {
                try { result.SetResult(run()); }
                catch (Exception exception) { result.SetException(exception); }
            }, () => result.SetResult(dropped));

            if (!_running)
            {
                _running = true;
                _ = Task.Run(Drain);
            }
        }

        return result.Task;
    }

    private void Drain()
    {
        while (true)
        {
            WorkItem? item;
            lock (_gate)
            {
                item = _pending;
                _pending = null;
                if (item is null)
                {
                    _running = false;
                    return;
                }
            }
            item.Run();
        }
    }

    private sealed record WorkItem(Action Run, Action Drop);
}
