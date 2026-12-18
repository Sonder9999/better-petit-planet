using System;
using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;

public sealed record StaticGridPackage(int Version, MapMetadata Metadata,
    ImmutableArray<NavCell> Cells, ImmutableArray<GridLink> Links);

/// <summary>North-up cell centers. Resources are explicitly supplied by the application.</summary>
public sealed class StaticGridNavMapSource : INavMapSource
{
    private readonly INavGridProvider _map;

    public StaticGridNavMapSource(StaticGridPackage package, ReadOnlyMemory<byte> atlas = default,
        CancellationToken ct = default)
    {
        if (package is not { Version: 1, Metadata: not null } || package.Cells.IsDefault || package.Links.IsDefault)
            throw new InvalidDataException("Unsupported or incomplete grid package.");
        if (package.Metadata.Atlas is { } asset && (atlas.IsEmpty ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(atlas.Span)), asset.Digest, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Missing atlas or digest mismatch.");
        _map = GridEdgeBuilder.Build(package.Metadata, package.Cells, package.Links, ct);
    }

    public static StaticGridNavMapSource FromJson(string json, ReadOnlyMemory<byte> atlas = default,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter() }
        };
        var package = JsonSerializer.Deserialize<StaticGridPackage>(json, options)
            ?? throw new InvalidDataException("Empty grid package.");
        return new(package, atlas, ct);
    }

    public ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (mapId != _map.Metadata.Key.Id) throw new InvalidDataException("Map identity mismatch.");
        return ValueTask.FromResult(_map);
    }
}
