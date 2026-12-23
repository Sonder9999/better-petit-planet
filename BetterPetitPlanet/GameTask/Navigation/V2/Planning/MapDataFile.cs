using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using Serilog;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

// Keep one revision per island, replacing the file atomically across sessions.
internal sealed class MapDataFile<T>(string path) where T : class
{
    private sealed record Entry(string Revision, T Data);
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal T? Load(MapKey key)
    {
        lock (Gate)
        {
            try { return Current(Read(), key); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Cannot read navigation data {Path}", path);
                return null;
            }
        }
    }

    internal void Update(MapKey key, Func<T?, T> update)
    {
        lock (Gate)
        {
            string temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                var maps = Read();
                maps[key.Id] = new(key.Revision, update(Current(maps, key)));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                File.WriteAllText(temp, JsonSerializer.Serialize(maps, Options));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warning(ex, "Cannot save navigation data {Path}", path);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Log.Warning(ex, "Cannot remove temporary navigation data {Path}", temp); }
            }
        }
    }

    private static T? Current(Dictionary<string, Entry> maps, MapKey key) =>
        maps.TryGetValue(key.Id, out var entry) && entry?.Revision == key.Revision ? entry?.Data : null;

    private Dictionary<string, Entry> Read()
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path), Options) ?? []; }
        catch (JsonException ex)
        {
            Log.Warning(ex, "Invalid navigation data {Path}", path);
            return [];
        }
    }
}
