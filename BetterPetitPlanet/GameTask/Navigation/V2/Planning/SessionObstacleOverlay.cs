using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

public sealed class SessionObstacleOverlay : IObstacleOverlay
{
    private readonly INavGridProvider _grid;
    private readonly HashSet<CellId> _protected;
    private readonly List<(Contact Contact, ImmutableArray<CellId> Cells)> _entries = [];
    private readonly string? _persistencePath;
    private ImmutableHashSet<(CellId From, CellId To)> _blockedSteps = [];
    private long _version;

    public SessionObstacleOverlay(INavGridProvider grid, IEnumerable<CellId>? retreat = null, string? persistencePath = null)
    {
        _grid = grid;
        _persistencePath = string.IsNullOrWhiteSpace(persistencePath) ? null : persistencePath;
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

    private sealed record PersistedObstacleFile(string MapId, string Revision, List<PersistedCell> Cells);
    private sealed record PersistedCell(int Col, int Row, int Layer);

    private void LoadPersistedObstacles()
    {
        if (_persistencePath is null || !File.Exists(_persistencePath))
            return;
        try
        {
            var doc = JsonSerializer.Deserialize<PersistedObstacleFile>(File.ReadAllText(_persistencePath));
            if (doc is null ||
                !string.Equals(doc.MapId, _grid.Metadata.Key.Id, StringComparison.Ordinal) ||
                !string.Equals(doc.Revision, _grid.Metadata.Key.Revision, StringComparison.Ordinal) ||
                doc.Cells is null || doc.Cells.Count == 0)
                return;

            var loaded = ImmutableArray.CreateBuilder<CellId>();
            foreach (var c in doc.Cells)
            {
                var id = new CellId(c.Col, c.Row, c.Layer);
                if (_grid.TryGet(id, out _) && !_protected.Contains(id))
                    loaded.Add(id);
            }
            if (loaded.Count > 0)
            {
                var arr = loaded.ToImmutable();
                var synthetic = new Contact(arr[0], 0, BlockScope.Session, long.MaxValue, "persisted-obstacle");
                _entries.Add((synthetic, arr));
                _version++;
            }
        }
        catch
        {
            // Never disrupt navigation if persisted obstacle file is corrupt or unreadable.
        }
    }

    private void SavePersistedObstaclesLocked()
    {
        if (_persistencePath is null)
            return;
        try
        {
            // Persist only single-cell centers confirmed >=2 times (or previously persisted)
            // so a transient midday bright-sand optical-flow false positive never seals a beach with a 3x3 wall.
            var persisted = new HashSet<CellId>();
            var hitCounts = new Dictionary<CellId, int>();
            foreach (var (contact, cells) in _entries)
            {
                if (contact.SoftSeconds is not null || contact.Scope != BlockScope.Session)
                    continue;
                if (string.Equals(contact.EvidenceId, "persisted-obstacle", StringComparison.Ordinal))
                {
                    foreach (var cell in cells)
                        persisted.Add(cell);
                }
                else
                {
                    hitCounts[contact.Hit] = hitCounts.TryGetValue(contact.Hit, out int c) ? c + 1 : 1;
                    if (hitCounts[contact.Hit] >= 2)
                        persisted.Add(contact.Hit);
                }
            }
            if (persisted.Count == 0)
                return;
            var payload = new PersistedObstacleFile(
                _grid.Metadata.Key.Id,
                _grid.Metadata.Key.Revision,
                persisted.Select(c => new PersistedCell(c.Col, c.Row, c.Layer)).ToList());
            string? dir = Path.GetDirectoryName(_persistencePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_persistencePath, JsonSerializer.Serialize(payload));
        }
        catch
        {
            // Ignore persistence IO errors.
        }
    }
}
