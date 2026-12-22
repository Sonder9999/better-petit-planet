using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Navigation.Sources;

/// <summary>
/// Loads the active island navigation grid directly from the singleton IIslandCacheSession.
/// </summary>
public sealed class IslandNavigationMapSource(IIslandCacheSession cacheSession) : INavMapSource
{
    private readonly object _gate = new();
    private Guid _cachedRevisionId;
    private string? _cachedAtlasDir;
    private INavGridProvider? _cachedGrid;

    public async ValueTask<INavGridProvider> LoadAsync(string? atlasDirectory, CancellationToken ct)
    {
        var revision = cacheSession.Current ?? await Task.Run(() => cacheSession.Load(null, ct), ct).ConfigureAwait(false);
        if (revision.Atlas is null)
        {
            await cacheSession.EnsureAtlasAsync(atlasDirectory, ct).ConfigureAwait(false);
            revision = cacheSession.Current ?? revision;
        }

        lock (_gate)
        {
            if (_cachedGrid is not null &&
                _cachedRevisionId == revision.RevisionId &&
                string.Equals(_cachedAtlasDir, revision.Atlas?.DirectoryPath, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedGrid;
            }
        }

        var grid = await Task.Run(() => IslandGridAdapter.Convert(revision, ct), ct).ConfigureAwait(false);
        lock (_gate)
        {
            _cachedRevisionId = revision.RevisionId;
            _cachedAtlasDir = revision.Atlas?.DirectoryPath;
            _cachedGrid = grid;
        }
        return grid;
    }
}
