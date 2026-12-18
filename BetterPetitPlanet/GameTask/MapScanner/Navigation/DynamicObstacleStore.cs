using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

public sealed record DynamicObstacle(GridCell Cell, DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc, int Observations, string Reason);
public sealed record ObstacleUpdate(int AddedCells, int UpdatedCells, int ProtectedCellsSkipped);

/// <summary>
/// Map/UID/coordinate-transform scoped dynamic_obstacles.json, atomically replaced on mutation.
/// Reloads before each operation to avoid stale instances losing observations in this process.
/// Malformed or mismatched data is surfaced, never silently discarded. One runtime writer process is expected.
/// </summary>
public sealed class DynamicObstacleStore
{
    private static readonly ConcurrentDictionary<string, object> FileGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate;
    public NavigationScope Scope { get; }
    public string FilePath { get; }

    public DynamicObstacleStore(string rootDirectory, NavigationScope scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        Scope = scope;
        // Hash identity rather than inserting raw UID/map labels into filesystem paths.
        string identity = JsonSerializer.Serialize(scope, JsonOptions);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        FilePath = Path.Combine(Path.GetFullPath(rootDirectory), key, "dynamic_obstacles.json");
        _gate = FileGates.GetOrAdd(FilePath, _ => new object());
    }

    public IReadOnlyList<DynamicObstacle> ReadAll()
    {
        lock (_gate) return ReadDocument().Obstacles.AsReadOnly();
    }

    /// <summary>Returns a stable planning snapshot. Old entries can never override current stair protection.</summary>
    public IReadOnlySet<GridCell> GetBlockedCells(NavigationTopology topology)
    {
        ValidateTopology(topology);
        lock (_gate)
            return ReadDocument().Obstacles.Select(o => o.Cell)
                .Where(c => topology.IsWalkable(c) && !topology.IsStairProtected(c)).ToHashSet();
    }

    /// <summary>
    /// Records a stalled front cell with square/Chebyshev inflation. If the contact cell is stair-protected,
    /// reject the entire observation: do not poison neighboring approaches with speculative inflation.
    /// Inflation also excludes the caller-confirmed free position to avoid blocking the replanning start.
    /// </summary>
    public ObstacleUpdate RecordObstacle(NavigationTopology topology, GridCell contactCell,
        int inflationRadius = 1, string reason = "movement_stall", DateTimeOffset? observedAt = null,
        GridCell? confirmedFreeCell = null)
    {
        ValidateTopology(topology);
        if (!topology.Contains(contactCell)) throw new ArgumentOutOfRangeException(nameof(contactCell));
        if (contactCell == confirmedFreeCell) throw new ArgumentException("Contact cannot be the confirmed free cell.");
        if (inflationRadius is < 0 or > 8) throw new ArgumentOutOfRangeException(nameof(inflationRadius));
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (topology.IsStairProtected(contactCell)) return new ObstacleUpdate(0, 0, 1);
        var now = (observedAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        lock (_gate)
        {
            var entries = ReadDocument().Obstacles.ToDictionary(o => o.Cell);
            int added = 0, updated = 0, skipped = 0;
            for (int dr = -inflationRadius; dr <= inflationRadius; dr++)
                for (int dc = -inflationRadius; dc <= inflationRadius; dc++)
                {
                    var cell = new GridCell(contactCell.Col + dc, contactCell.Row + dr);
                    if (!topology.Contains(cell) || cell == confirmedFreeCell) continue;
                    if (topology.IsStairProtected(cell)) { skipped++; continue; }
                    if (!topology.IsWalkable(cell)) continue;
                    if (entries.TryGetValue(cell, out var old))
                    {
                        entries[cell] = old with
                        {
                            FirstSeenUtc = now < old.FirstSeenUtc ? now : old.FirstSeenUtc,
                            LastSeenUtc = now > old.LastSeenUtc ? now : old.LastSeenUtc,
                            Observations = checked(old.Observations + 1), Reason = reason,
                        };
                        updated++;
                    }
                    else
                    {
                        entries[cell] = new DynamicObstacle(cell, now, now, 1, reason);
                        added++;
                    }
                }
            if (added + updated > 0) Save(entries.Values);
            return new ObstacleUpdate(added, updated, skipped);
        }
    }

    public bool Remove(GridCell cell)
    {
        lock (_gate)
        {
            var entries = ReadDocument().Obstacles.ToDictionary(o => o.Cell);
            if (!entries.Remove(cell)) return false;
            Save(entries.Values);
            return true;
        }
    }

    private void ValidateTopology(NavigationTopology topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (topology.Scope != Scope) throw new ArgumentException("Obstacle store belongs to a different map/UID/grid.");
    }
    private ObstacleDocument ReadDocument()
    {
        if (!File.Exists(FilePath)) return new ObstacleDocument(1, Scope, new List<DynamicObstacle>());
        ObstacleDocument? document;
        try { document = JsonSerializer.Deserialize<ObstacleDocument>(File.ReadAllText(FilePath), JsonOptions); }
        catch (JsonException ex) { throw new InvalidDataException("Malformed dynamic obstacle JSON.", ex); }
        if (document is null || document.SchemaVersion != 1 || document.Scope != Scope || document.Obstacles is null)
            throw new InvalidDataException("Dynamic obstacle schema or map/UID/grid scope mismatch.");
        var seen = new HashSet<GridCell>();
        foreach (var entry in document.Obstacles)
            if (entry is null || (uint)entry.Cell.Col >= (uint)Scope.Grid.Width ||
                (uint)entry.Cell.Row >= (uint)Scope.Grid.Height || entry.Observations < 1 ||
                string.IsNullOrWhiteSpace(entry.Reason) || entry.FirstSeenUtc > entry.LastSeenUtc || !seen.Add(entry.Cell))
                throw new InvalidDataException("Invalid or duplicate dynamic obstacle entry.");
        return document;
    }

    private void Save(IEnumerable<DynamicObstacle> obstacles)
    {
        string directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".dynamic-obstacles-{Guid.NewGuid():N}.tmp");
        try
        {
            var document = new ObstacleDocument(1, Scope,
                obstacles.OrderBy(o => o.Cell.Row).ThenBy(o => o.Cell.Col).ToList());
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private sealed record ObstacleDocument(int SchemaVersion, NavigationScope Scope, List<DynamicObstacle> Obstacles);
}
