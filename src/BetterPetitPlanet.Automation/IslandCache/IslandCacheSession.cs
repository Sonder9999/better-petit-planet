using System.Diagnostics;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Automation.IslandCache;

public enum IslandCacheState { Unloaded, ConsentRequired, Discovering, Loading, Ready, Stale, Failed }

public sealed record IslandAtlasBinding(Guid RevisionId, string DirectoryPath, string ImagePath, int PixelsPerCell);

internal interface IIslandAtlasAligner
{
    IslandAtlasBinding? Align(string? directory, MapRevision revision,
        Action<IslandAtlasBinding, Action> commit, CancellationToken stop);
}

public sealed record MapRevision(Guid RevisionId, GameCacheSnapshot Snapshot,
    GameCacheFusionResult FusedTerrain, IslandDiagnosticsReport Diagnostics)
{
    public IslandAtlasBinding? Atlas { get; init; }
}

public interface IMapRevisionView
{
    bool HasConsent { get; }
    IslandCacheState State { get; }
    MapRevision? Current { get; }
    event Action<IslandCacheState>? Changed;
    bool IsCurrent(Guid revisionId);
}

/// <summary>Scans can publish against a revision without changing consent or selecting islands.</summary>
public interface IMapRevisionSource : IMapRevisionView
{
    MapRevision GetOrLoad(CancellationToken stop);
    void Publish(Guid revisionId, Action publish);
}

public interface IIslandAtlasSource : IMapRevisionView
{
    Task<MapRevision> GetAlignedRevisionAsync(string? directory, CancellationToken stop);
}

public interface IIslandCacheSession : IMapRevisionSource, IIslandAtlasSource
{
    void AcceptDisclaimer();
    IReadOnlyList<GameCacheSnapshot> Discover(string? directory, CancellationToken stop);
    MapRevision Load(GameCacheSnapshot? selected, CancellationToken stop);
    bool CacheLoaded => Current is not null;
    bool AtlasReady => Current?.Atlas is not null;
    Task<IslandAtlasBinding?> EnsureAtlasAsync(string? directory, CancellationToken stop);
}

// Serialize discovery and fusion on the caller’s worker. Keep the state lock free for watcher events.
internal sealed partial class IslandCacheSession(AppPathResolver paths, IConfigService config, TimeProvider clock,
    IIslandAtlasAligner aligner)
    : IIslandCacheSession, IDisposable
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;
    private ITimer? _timer;
    private GameCacheSnapshot? _source;
    private MapRevision? _current;
    private IslandCacheState _state = config.Config.General.BlueprintGuideDisclaimerAccepted
        ? IslandCacheState.Unloaded : IslandCacheState.ConsentRequired;
    private string? _scratch;
    private Task _notifications = Task.CompletedTask;
    private long? _lastChange;
    private bool _disposed;

    public event Action<IslandCacheState>? Changed;
    public bool HasConsent => config.Config.General.BlueprintGuideDisclaimerAccepted;

    public IslandCacheState State
    {
        get { lock (_gate) return HasConsent ? _state : IslandCacheState.ConsentRequired; }
    }

    public MapRevision? Current
    {
        get { lock (_gate) return HasConsent && _lastChange is null && !_disposed ? _current : null; }
    }

    public bool IsCurrent(Guid revisionId) => Current?.RevisionId == revisionId;

    public MapRevision GetOrLoad(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        return Current ?? Load(null, stop);
    }

    public async Task<MapRevision> GetAlignedRevisionAsync(string? directory, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var revision = Current ?? await Task.Run(() => Load(null, stop), stop).ConfigureAwait(false);
        if (revision.Atlas is not null && directory is null) return revision;
        var binding = await EnsureAtlasAsync(revision, directory, stop).ConfigureAwait(false);
        if (Current is not { } current || current.RevisionId != revision.RevisionId || current.Atlas != binding)
            throw new InvalidOperationException("MapRevisionStale");
        return current;
    }

    public void Publish(Guid revisionId, Action publish)
    {
        lock (_gate)
        {
            if (!IsCurrent(revisionId))
                throw new InvalidOperationException("MapRevisionStale");
            publish();
        }
    }

    public Task<IslandAtlasBinding?> EnsureAtlasAsync(string? directory, CancellationToken stop) =>
        EnsureAtlasAsync(Current ?? throw new InvalidOperationException("MapCacheTerrainUnavailable"), directory, stop);

    private async Task<IslandAtlasBinding?> EnsureAtlasAsync(MapRevision requested, string? directory, CancellationToken stop)
    {
        await _reader.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            if (Current is not { } revision || revision.RevisionId != requested.RevisionId)
                throw new InvalidOperationException("MapRevisionStale");
            return await Task.Run(() => aligner.Align(directory, revision, (binding, publish) =>
                Publish(revision.RevisionId, () =>
                {
                    stop.ThrowIfCancellationRequested();
                    publish();
                    _current = revision with { Atlas = binding };
                    SetState(IslandCacheState.Ready);
                }), stop), stop).ConfigureAwait(false);
        }
        finally { _reader.Release(); }
    }

    public void AcceptDisclaimer()
    {
        config.Update(current => current with
        {
            General = current.General with { BlueprintGuideDisclaimerAccepted = true }
        });
        lock (_gate)
        {
            if (_state == IslandCacheState.ConsentRequired)
                SetState(IslandCacheState.Unloaded);
        }
    }

    private void RequireConsent()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (HasConsent) return;
        StopWatching();
        _source = null;
        SetState(IslandCacheState.ConsentRequired);
        throw new UnauthorizedAccessException("IslandCacheConsentRequired");
    }

    public IReadOnlyList<GameCacheSnapshot> Discover(string? directory, CancellationToken stop)
    {
        _reader.Wait(stop);
        try
        {
            lock (_gate)
            {
                RequireConsent();
                // Listing choices must not invalidate another consumer's active revision.
                if (_source is null) SetState(IslandCacheState.Discovering);
            }
            var sets = FindSources(directory, stop);
            lock (_gate)
            {
                RequireConsent();
                if (_state == IslandCacheState.Discovering) SetState(IslandCacheState.Unloaded);
            }
            return sets;
        }
        catch (Exception error)
        {
            lock (_gate)
                if (_state == IslandCacheState.Discovering) Fail(error);
            throw;
        }
        finally { _reader.Release(); }
    }

    private IReadOnlyList<GameCacheSnapshot> FindSources(string? directory, CancellationToken stop)
    {
        IEnumerable<string> roots = string.IsNullOrWhiteSpace(directory)
            ? paths.GameCacheSearchRoots(config.Config.General.GameExecutablePath)
            : [paths.ResolveConfiguredPath(directory)];
        return GameCacheSnapshotService.DiscoverCacheSets(roots, null, stop);
    }

    public MapRevision Load(GameCacheSnapshot? selected, CancellationToken stop)
    {
        _reader.Wait(stop);
        string? scratch = null;
        try
        {
            lock (_gate)
            {
                RequireConsent();
                selected ??= _source;
                if (selected is not null && _source is not null && SameIsland(_source, selected))
                {
                    if (_lastChange.HasValue) throw new InvalidOperationException("MapRevisionStale");
                    if (_current is { } ready) return ready;
                }
                StopWatching();
                _source = selected;
                SetState(IslandCacheState.Discovering);
            }
            selected ??= FindSources(null, stop).FirstOrDefault()
                ?? throw new FileNotFoundException("MapCacheTerrainUnavailable");
            lock (_gate)
            {
                RequireConsent();
                _source = selected;
                Watch(selected);
                SetState(IslandCacheState.Loading);
            }

            scratch = paths.CachePath($"island/{Guid.NewGuid():N}");
            var snapshot = CopySnapshot(scratch, selected, stop);
            var terrain = GameCacheTerrainFuser.Reconstruct(snapshot, 32, stop);
            var revision = new MapRevision(Guid.NewGuid(), snapshot, terrain, IslandTerrainDiagnostics.Analyze(terrain));
            stop.ThrowIfCancellationRequested();
            string? previous;
            lock (_gate)
            {
                RequireConsent();
                if (_lastChange.HasValue || _state != IslandCacheState.Loading)
                    throw new InvalidOperationException("MapRevisionStale");
                previous = _scratch;
                _scratch = scratch;
                scratch = null;
                _current = revision;
                SetState(IslandCacheState.Ready);
            }
            Cleanup(previous);
            return revision;
        }
        catch (Exception error)
        {
            lock (_gate)
                if ((_state is IslandCacheState.Discovering or IslandCacheState.Loading) && !_lastChange.HasValue)
                    Fail(error);
            throw;
        }
        finally
        {
            Cleanup(scratch);
            _reader.Release();
        }
    }

    private static GameCacheSnapshot CopySnapshot(string scratch, GameCacheSnapshot selected, CancellationToken stop)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return GameCacheSnapshotService.SyncSelectedSnapshot(scratch, selected, stop); }
            catch (IOException) when (attempt < 3)
            {
                if (stop.WaitHandle.WaitOne(180)) stop.ThrowIfCancellationRequested();
            }
        }
    }

    private static bool SameIsland(GameCacheSnapshot a, GameCacheSnapshot b) =>
        a.UID == b.UID && a.MapKey == b.MapKey &&
        string.Equals(a.SnapshotRoot, b.SnapshotRoot, StringComparison.OrdinalIgnoreCase);

    private void Watch(GameCacheSnapshot source)
    {
        var watcher = new FileSystemWatcher(source.SnapshotRoot)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
        };
        _watcher = watcher;
        watcher.Filters.Add("*.nav");
        watcher.Filters.Add("*.bin");
        watcher.Filters.Add("*.cache");
        watcher.Created += ChangedFile;
        watcher.Changed += ChangedFile;
        watcher.Deleted += ChangedFile;
        watcher.Renamed += ChangedFile;
        watcher.Error += (_, args) =>
        {
            lock (_gate)
            {
                if (_watcher != watcher) return;
                StopWatching();
                Fail(args.GetException());
            }
        };
        try { watcher.EnableRaisingEvents = true; }
        catch
        {
            StopWatching();
            throw;
        }

        void ChangedFile(object sender, FileSystemEventArgs args)
        {
            if (!Relevant(args.FullPath) && !(args is RenamedEventArgs rename && Relevant(rename.OldFullPath)))
                return;
            lock (_gate)
            {
                if (_watcher != watcher) return;
                // Invalidate immediately, but coalesce notifications until the save has settled.
                _lastChange = clock.GetTimestamp();
                _timer ??= clock.CreateTimer(Debounce, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
            }
        }

        bool Relevant(string path)
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".cache", StringComparison.OrdinalIgnoreCase))
                return string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "SceneUgcCache",
                    StringComparison.OrdinalIgnoreCase);
            return string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "Uid_" + source.UID,
                StringComparison.OrdinalIgnoreCase) &&
                (name.StartsWith("navmesh_" + source.MapKey.Prefix + "_", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith(source.MapKey.Prefix + "_", StringComparison.OrdinalIgnoreCase));
        }
    }

    private void Debounce(object? unused)
    {
        lock (_gate)
        {
            if (_lastChange is not { } changed) return;
            var remaining = QuietPeriod - clock.GetElapsedTime(changed);
            if (remaining > TimeSpan.Zero)
            {
                _timer!.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            _lastChange = null;
            SetState(IslandCacheState.Stale);
        }
    }

    private void StopWatching()
    {
        var watcher = _watcher;
        _watcher = null;
        watcher?.Dispose();
        _timer?.Dispose();
        _timer = null;
        _lastChange = null;
    }

    private void Fail(Exception error)
    {
        if (error is OperationCanceledException)
            SetState(_source is null ? IslandCacheState.Unloaded : IslandCacheState.Stale);
        else
        {
            Trace.TraceWarning("IslandCacheFailed ErrorType={0}", error.GetType().Name);
            SetState(IslandCacheState.Failed);
        }
    }

    private void SetState(IslandCacheState state)
    {
        _state = state;
        if (state != IslandCacheState.Ready) _current = null;
        if (Changed is not { } listeners) return;
        // Preserve transition order without running subscribers under the session lock.
        _notifications = _notifications.ContinueWith(_ =>
        {
            foreach (Action<IslandCacheState> listener in listeners.GetInvocationList())
            {
                try { listener(state); }
                catch (Exception error)
                {
                    Trace.TraceWarning("IslandCacheSubscriberFailed ErrorType={0}", error.GetType().Name);
                }
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static void Cleanup(string? scratch)
    {
        if (scratch is null) return;
        try { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("IslandSnapshotCleanupFailed ErrorType={0}", error.GetType().Name);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopWatching();
            SetState(IslandCacheState.Unloaded);
        }
        Cleanup(_scratch);
    }
}
