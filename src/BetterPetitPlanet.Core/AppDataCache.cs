using System.Collections.Concurrent;

namespace BetterPetitPlanet.Core;

public sealed class AppDataCache<T>
{
    private readonly ConcurrentDictionary<string, Entry> _values = new(StringComparer.OrdinalIgnoreCase);

    public T Get(string key, AppDataSnapshot snapshot, Func<AppDataSnapshot, string, T> load) =>
        _values.AddOrUpdate(key,
            static (name, args) => new(args.Snapshot, new(() => args.Load(args.Snapshot, name))),
            static (name, entry, args) => ReferenceEquals(entry.Snapshot, args.Snapshot)
                ? entry : new(args.Snapshot, new(() => args.Load(args.Snapshot, name))),
            (Snapshot: snapshot, Load: load)).Value.Value;

    private sealed record Entry(AppDataSnapshot Snapshot, Lazy<T> Value);
}
