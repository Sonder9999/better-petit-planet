using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

public interface INavGridProvider
{
    MapMetadata Metadata { get; }
    IEnumerable<NavCell> Cells { get; }
    bool TryGet(CellId id, out NavCell cell);
    ImmutableArray<NavCell> At(int col, int row);
    ImmutableArray<NavEdge> EdgesFrom(CellId from);
}
public interface INavMapSource
{
    ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct);
}
