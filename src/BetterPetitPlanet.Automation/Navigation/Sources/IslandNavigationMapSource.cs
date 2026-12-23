using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Navigation.Sources;

/// <summary>Share one immutable grid across overlapping requests for the same terrain and atlas.</summary>
public sealed class IslandNavigationMapSource(IIslandAtlasSource source) : INavMapSource
{
    private readonly SemaphoreSlim _conversion = new(1, 1);
    private Guid _cachedRevisionId;
    private IslandAtlasBinding? _cachedAtlas;
    private INavGridProvider? _cachedGrid;

    public async ValueTask<INavGridProvider> LoadAsync(string? atlasDirectory, CancellationToken ct)
    {
        var revision = await source.GetAlignedRevisionAsync(atlasDirectory, ct).ConfigureAwait(false);
        await _conversion.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureCurrent();
            if (_cachedGrid is not null && _cachedRevisionId == revision.RevisionId && _cachedAtlas == revision.Atlas)
                return _cachedGrid;

            var grid = await Task.Run(() => IslandGridAdapter.Convert(revision, ct), ct).ConfigureAwait(false);
            EnsureCurrent();
            _cachedRevisionId = revision.RevisionId;
            _cachedAtlas = revision.Atlas;
            _cachedGrid = grid;
            return grid;
        }
        finally { _conversion.Release(); }

        void EnsureCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (source.Current is not { } current || current.RevisionId != revision.RevisionId || current.Atlas != revision.Atlas)
                throw new InvalidOperationException("MapRevisionStale");
        }
    }
}
