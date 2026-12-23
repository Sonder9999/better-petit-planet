using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Navigation.Planning;

public sealed class SessionObstacleOverlay : IObstacleOverlay
{
    private readonly INavGridProvider _grid;
    private readonly HashSet<CellId> _protected;
    private readonly List<(Contact Contact, ImmutableArray<CellId> Cells)> _entries = [];
    private readonly string? _persistencePath;
    private readonly MapDataFile<LearnedObstacles>? _learned;
    private readonly int _confirmationCount;
    private ImmutableHashSet<(CellId From, CellId To)> _blockedSteps = [];
    private long _version;

    public SessionObstacleOverlay(INavGridProvider grid, IEnumerable<CellId>? retreat = null,
        string? persistencePath = null, bool versioned = true, int confirmationCount = 2)
    {
        _grid = grid;
        _persistencePath = string.IsNullOrWhiteSpace(persistencePath) ? null : persistencePath;
        if (versioned && _persistencePath is not null) _learned = new(_persistencePath);
        _confirmationCount = Math.Max(1, confirmationCount);
        _protected = retreat?.ToHashSet() ?? [];
        foreach (var cell in grid.Cells)
        foreach (var edge in grid.EdgesFrom(cell.Id))
        {
            if (edge.Kind != EdgeKind.Stair) continue;
            foreach (var end in new[] { edge.From, edge.To })
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
                _protected.Add(new(end.Col + x, end.Row + y, end.Layer));
        }
        LoadPersistedObstacles();
    }

    public ObstacleView Record(Contact hit, ImmutableHashSet<CellId> confirmedFree, long nowMs)
    {
        if (!_grid.TryGet(hit.Hit, out _) || hit.Radius is < 0 or > 1 || !Enum.IsDefined(hit.Scope) ||
            hit.ExpiresAtMs <= nowMs || string.IsNullOrWhiteSpace(hit.EvidenceId) ||
            hit.SoftSeconds is double s && (s <= 0 || !double.IsFinite(s) || hit.Scope != BlockScope.Sweep))
            throw new ArgumentException("Invalid contact.", nameof(hit));
        lock (_entries)
        {
            Expire(nowMs);
            var cells = ImmutableArray.CreateBuilder<CellId>();
            for (int x = -hit.Radius; x <= hit.Radius; x++)
            for (int y = -hit.Radius; y <= hit.Radius; y++)
            {
                var id = new CellId(hit.Hit.Col + x, hit.Hit.Row + y, hit.Hit.Layer);
                if (!_grid.TryGet(id, out _) || confirmedFree.Contains(id) ||
                    _protected.Contains(id) && (id != hit.Hit || hit.SoftSeconds.HasValue)) continue;
                cells.Add(id);
            }
            if (cells.Count != 0 && !confirmedFree.Contains(hit.Hit))
            {
                _entries.Add((hit, cells.ToImmutable()));
                _version++;
                if (hit.SoftSeconds is null && hit.Scope == BlockScope.Session)
                    SavePersistedObstaclesLocked();
            }
            return Snapshot(nowMs);
        }
    }

    public void BlockStep(NavEdge edge)
    {
        if (edge.Kind != EdgeKind.Step) throw new ArgumentException("Expected a step.", nameof(edge));
        lock (_entries)
        {
            if (_blockedSteps.Contains((edge.From, edge.To))) return;
            _blockedSteps = _blockedSteps.Add((edge.From, edge.To));
            _version++;
            if (_learned is not null) SavePersistedObstaclesLocked();
        }
    }

    public ObstacleView Snapshot(long nowMs)
    {
        lock (_entries)
        {
            Expire(nowMs);
            var hard = ImmutableHashSet.CreateBuilder<CellId>();
            var soft = ImmutableDictionary.CreateBuilder<CellId, double>();
            foreach (var (contact, cells) in _entries)
            foreach (var cell in cells)
            {
                if (contact.SoftSeconds is double seconds)
                    soft[cell] = Math.Max(soft.GetValueOrDefault(cell), seconds);
                else hard.Add(cell);
            }
            return new(_grid.Metadata.Key, _version, hard.ToImmutable(), soft.ToImmutable()) { BlockedSteps = _blockedSteps };
        }
    }

    public void EndSweep()
    {
        lock (_entries)
        {
            _entries.RemoveAll(e => e.Contact.Scope == BlockScope.Sweep);
            _version++;
        }
    }

    private void Expire(long nowMs)
    {
        if (_entries.RemoveAll(e => e.Contact.ExpiresAtMs <= nowMs) > 0) _version++;
    }

    private sealed record PersistedObstacleFile(string MapId, string Revision, List<CellId> Cells);
    private readonly record struct BlockedStep(CellId From, CellId To);
    private sealed record LearnedObstacles(CellId[] Cells, BlockedStep[] BlockedSteps);

    private void LoadPersistedObstacles()
    {
        if (_persistencePath is null || !File.Exists(_persistencePath)) return;
        var key = _grid.Metadata.Key;
        try
        {
            IEnumerable<CellId> cells;
            if (_learned is not null)
            {
                if (_learned.Load(key) is not { } saved) return;
                cells = saved.Cells ?? [];
                foreach (var step in saved.BlockedSteps ?? [])
                    if (_grid.TryGet(step.From, out _) && _grid.EdgesFrom(step.From)
                        .Any(edge => edge.Kind == EdgeKind.Step && edge.To == step.To))
                        _blockedSteps = _blockedSteps.Add((step.From, step.To));
            }
            else
            {
                var doc = JsonSerializer.Deserialize<PersistedObstacleFile>(File.ReadAllText(_persistencePath));
                if (doc is null || doc.MapId != key.Id || doc.Revision != key.Revision) return;
                cells = doc.Cells ?? [];
            }
            var loaded = cells.Where(id => _grid.TryGet(id, out _) && !_protected.Contains(id)).ToImmutableArray();
            if (!loaded.IsEmpty)
                _entries.Add((new Contact(loaded[0], 0, BlockScope.Session, long.MaxValue, "persisted-obstacle"), loaded));
            if (!loaded.IsEmpty || !_blockedSteps.IsEmpty) _version++;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("LoadObstaclesFailed Path={0} Error={1}", _persistencePath, ex.Message);
        }
    }

    private void SavePersistedObstaclesLocked()
    {
        if (_persistencePath is null) return;
        try
        {
            var hitCounts = new Dictionary<CellId, int>();
            var persisted = new HashSet<CellId>();
            foreach (var (contact, cells) in _entries)
            {
                if (contact.SoftSeconds is not null || contact.Scope != BlockScope.Session)
                    continue;
                if (contact.EvidenceId == "persisted-obstacle")
                {
                    foreach (var c in cells) persisted.Add(c);
                }
                else
                {
                    hitCounts[contact.Hit] = hitCounts.TryGetValue(contact.Hit, out int c) ? c + 1 : 1;
                    if (hitCounts[contact.Hit] >= _confirmationCount)
                        persisted.Add(contact.Hit);
                }
            }
            if (_learned is not null)
            {
                persisted.ExceptWith(_protected);
                if (persisted.Count == 0 && _blockedSteps.IsEmpty) return;
                var steps = _blockedSteps.Select(pair => new BlockedStep(pair.From, pair.To));
                _learned.Update(_grid.Metadata.Key, previous => new(
                    [.. persisted.Union(previous?.Cells ?? [])], [.. steps.Union(previous?.BlockedSteps ?? [])]));
                return;
            }
            if (persisted.Count == 0) return;
            var payload = new PersistedObstacleFile(_grid.Metadata.Key.Id, _grid.Metadata.Key.Revision, persisted.ToList());
            string? dir = Path.GetDirectoryName(_persistencePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_persistencePath, JsonSerializer.Serialize(payload));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("SaveObstaclesFailed Path={0} Error={1}", _persistencePath, ex.Message);
        }
    }
}
