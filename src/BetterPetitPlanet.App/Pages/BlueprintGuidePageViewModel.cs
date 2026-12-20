using System.Diagnostics;
using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation.Modules.BlueprintGuide;
using BetterPetitPlanet.Automation.IslandCache;
using Microsoft.Win32;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class BlueprintGuidePageViewModel : ObservableObject, IBlueprintViewportHost
{
    private readonly BlueprintGuideService _service;
    private readonly IIslandCacheSession _cache;
    private readonly UILocalization _text;
    private readonly AppLifetime _lifetime;
    private CancellationTokenSource? _watch;
    private string? _manualDirectory;
    private string _statusKey = "Waiting";
    private LiveCacheLoadResult? _live;
    private BlueprintGrid? _target;
    private SavePulseDelta? _pulse;
    private bool _initialized;
    private bool _suppressSelectionClear;
    private Guid? _syncingRevisionId;

    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private bool _accepted;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _watching;
    [ObservableProperty] private bool _clickThrough;
    [ObservableProperty] private bool _overlayOpen;
    [ObservableProperty] private double _overlayOpacity = 0.93;
    [ObservableProperty] private IReadOnlyList<GameCacheSnapshot> _cacheSets = [];
    [ObservableProperty] private GameCacheSnapshot? _selectedCache;

    public BlueprintGuidePageViewModel(BlueprintGuideService service, IIslandCacheSession cache,
        UILocalization text, AppLifetime lifetime)
    {
        _service = service;
        _cache = cache;
        _text = text;
        _lifetime = lifetime;
        Accepted = cache.HasConsent;
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        cache.Changed += state => dispatcher.InvokeAsync(RefreshSession);
        text.Changed += (_, _) => RefreshLabels();
        RefreshLabels();
        if (cache.Current is not null)
            RefreshSession();
    }

    private void RefreshSession()
    {
        Accepted = _cache.HasConsent;
        if (_cache.Current is { } current)
        {
            if (_live?.RevisionId == current.RevisionId || _syncingRevisionId == current.RevisionId)
                return;
            _syncingRevisionId = current.RevisionId;
            _ = _lifetime.TrackAsync(AdoptSharedRevisionAsync(current));
            return;
        }
        if (_live is null || _cache.IsCurrent(_live.RevisionId)) return;
        if (Watching) _previousDiff = Diff;
        _live = null;
        Recompute();
        OnPropertyChanged(nameof(CanExport));
        StatusChanged(Watching ? "Monitoring" : "Waiting");
    }

    private async Task AdoptSharedRevisionAsync(MapRevision revision)
    {
        try
        {
            var result = await Task.Run(() => _service.FromRevision(revision), _lifetime.Token);
            if (!_cache.IsCurrent(revision.RevisionId)) return;
            EnsureCacheSetSelected(revision.Snapshot);
            ApplyLiveCacheResult(result);
            StatusChanged(Watching ? "Monitoring" : "Synced");
        }
        catch (OperationCanceledException) when (_lifetime.Token.IsCancellationRequested) { }
        catch (Exception error) { Fail("ReadError", error); }
        finally
        {
            if (_syncingRevisionId == revision.RevisionId)
                _syncingRevisionId = null;
        }
    }

    private void EnsureCacheSetSelected(GameCacheSnapshot snapshot)
    {
        var match = CacheSets.FirstOrDefault(c => c.UID == snapshot.UID && c.MapKey == snapshot.MapKey &&
            string.Equals(c.SnapshotRoot, snapshot.SnapshotRoot, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            CacheSets = [.. CacheSets, snapshot];
            match = snapshot;
        }
        if (SelectedCache != match)
        {
            _suppressSelectionClear = true;
            try { SelectedCache = match; }
            finally { _suppressSelectionClear = false; }
        }
    }

    public bool Available => !Busy;
    public bool CanManualSync => CanSync && !Watching;
    public string NoticeError => _statusKey == "ConfigError" ? Status : "";
    public bool CanExport => _live is not null && !Busy && _cache.IsCurrent(_live.RevisionId);
    public bool CanSync => SelectedCache is not null && !Busy;
    public string WatchLabel => T(Watching ? "Stop" : "Watch");
    public string OverlayLabel => T(OverlayOpen ? "HideOverlay" : "Overlay");
    public string Status => T(_statusKey);
    public string? SearchDirectory => _manualDirectory;

    private string T(string key, params (string Name, object? Value)[] values) =>
        _text.Get("UI.Blueprint." + key, values);

    private void StatusChanged(string key)
    {
        _statusKey = key;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(NoticeError));
    }

    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanSync));
        OnPropertyChanged(nameof(CanManualSync));
        OnPropertyChanged(nameof(Available));
    }

    partial void OnWatchingChanged(bool value)
    {
        OnPropertyChanged(nameof(WatchLabel));
        OnPropertyChanged(nameof(CanManualSync));
    }
    partial void OnOverlayOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(OverlayLabel));
        if (!value) ClickThrough = false;
        Render();
    }

    partial void OnSelectedCacheChanged(GameCacheSnapshot? value)
    {
        if (!_suppressSelectionClear)
        {
            StopWatching();
            _live = null;
            _pulse = null;
            _previousDiff = null;
            Recompute();
        }
        OnPropertyChanged(nameof(CanSync));
        OnPropertyChanged(nameof(CanManualSync));
        OnPropertyChanged(nameof(Available));
        OnPropertyChanged(nameof(CanExport));
        if (!_suppressSelectionClear)
            StatusChanged(value is null ? "NoCache" : "Waiting");
    }

    public Task ActivateAsync()
    {
        Accepted = _cache.HasConsent;
        if (!Accepted) return Task.CompletedTask;
        if (_cache.Current is { } current && _live?.RevisionId != current.RevisionId)
            RefreshSession();
        if (_initialized) return Task.CompletedTask;
        _initialized = true;
        return DiscoverAsync();
    }

    [RelayCommand]
    private async Task AcceptAsync()
    {
        if (!Confirmed) return;
        try
        {
            _cache.AcceptDisclaimer();
            await ActivateAsync();
        }
        catch (Exception error) { Fail("ConfigError", error); }
    }

    [RelayCommand]
    private Task BrowseAsync()
    {
        if (!Accepted || Busy) return Task.CompletedTask;
        var dialog = new OpenFolderDialog { Title = T("FolderTitle"), InitialDirectory = _manualDirectory ?? "" };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        _manualDirectory = dialog.FolderName;
        return DiscoverAsync();
    }

    [RelayCommand]
    private Task AutoAsync()
    {
        _manualDirectory = null;
        return DiscoverAsync();
    }

    [RelayCommand]
    private Task DiscoverAsync() => RunAsync("DiscoveryError", async stop =>
    {
        StopWatching();
        var previous = SelectedCache;
        SelectedCache = null;
        CacheSets = [];
        OnPropertyChanged(nameof(SearchDirectory));
        CacheSets = await Task.Run(() => _service.DiscoverCacheSets(_manualDirectory, stop), stop);
        SelectedCache = CacheSets.FirstOrDefault(c => c.UID == previous?.UID && c.MapKey == previous.MapKey
            && c.SnapshotRoot == previous.SnapshotRoot) ?? CacheSets.FirstOrDefault();
        StatusChanged(SelectedCache is null ? "NoCache" : "Waiting");
    });

    [RelayCommand]
    private Task ImportAsync()
    {
        if (!Accepted || Busy) return Task.CompletedTask;
        var dialog = new OpenFileDialog { Title = T("Import"), Filter = T("Filter") };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        return RunAsync("ImportError", async stop =>
        {
            LoadBlueprintGrid(await _service.ImportAsync(dialog.FileName, stop));
            StatusChanged("Imported");
        });
    }

    [RelayCommand]
    private Task ExportAsync(string mode)
    {
        if (!Accepted || !CanExport || _live is not { } live) return Task.CompletedTask;
        bool full = mode == "full";
        var dialog = new SaveFileDialog
        {
            Title = T(full ? "Export" : "Terrain"), Filter = T("Filter"), DefaultExt = ".json",
            InitialDirectory = _service.OutputDirectory,
            FileName = $"petitmaker_{live.Diagnostics.MapKeyPrefix}_{mode}.json"
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        return RunAsync("ExportError", async stop =>
        {
            await _service.ExportPetitMakerJSONAsync(live, dialog.FileName, full, stop);
            StatusChanged("Exported");
        });
    }

    [RelayCommand]
    private Task SyncAsync() => SelectedCache is { } selected && !Watching
        ? RunAsync("ReadError", stop => LoadAsync(selected, stop)) : Task.CompletedTask;

    private async Task LoadAsync(GameCacheSnapshot selected, CancellationToken stop)
    {
        var result = await _service.LoadLiveCacheAsync(selected, stop);
        stop.ThrowIfCancellationRequested();
        if (selected != SelectedCache) return;
        ApplyLiveCacheResult(result);
        StatusChanged(Watching ? "Monitoring" : "Synced");
    }

    [RelayCommand]
    private void ToggleWatch()
    {
        if (Watching) { StopWatching(); return; }
        if (!CanSync || !Accepted || SelectedCache is not { } selected) return;
        _watch = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Watching = true;
        StatusChanged("Monitoring");
        _ = _lifetime.TrackAsync(WatchAsync(selected, _watch));
    }

    private async Task WatchAsync(GameCacheSnapshot selected, CancellationTokenSource session)
    {
        try
        {
            await foreach (var source in _service.WatchAsync(selected, session.Token))
            {
                try { await LoadAsync(source, session.Token); }
                catch (Exception error) when (!session.IsCancellationRequested) { Fail("ReadError", error); }
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (Exception error) { Fail("WatchError", error); }
        finally
        {
            if (_watch == session)
            {
                _watch = null;
                Watching = false;
            }
            session.Dispose();
        }
    }

    private void StopWatching()
    {
        if (_watch is null) return;
        _watch.Cancel();
        _watch = null;
        Watching = false;
        StatusChanged("Stopped");
    }

    private Task RunAsync(string failure, Func<CancellationToken, Task> work)
    {
        if (!Accepted || Busy) return Task.CompletedTask;
        return _lifetime.TrackAsync(RunCoreAsync());

        async Task RunCoreAsync()
        {
            Busy = true;
            StatusChanged("Working");
            try { await work(_lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.Token.IsCancellationRequested) { }
            catch (Exception error) { Fail(failure, error); }
            finally { Busy = false; }
        }
    }

    private void Fail(string key, Exception error)
    {
        Trace.TraceWarning("BlueprintGuide {0} {1}", key, error.GetType().Name);
        StatusChanged(key);
    }
}
