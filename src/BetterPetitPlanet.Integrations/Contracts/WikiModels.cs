using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.Integrations.Contracts;

public enum WikiCategory { Recipes, Fish, Crops, Flowers, Bugs, ShoreCreatures, Neighbors, Materials }

public sealed record WikiItemSummary(
    string Id,
    string Slug,
    WikiCategory Category,
    string Name,
    string SubCategory,
    string RarityOrTag,
    string IconURL,
    int? SellPrice,
    string ShortNote);

public sealed record WikiItemDetail(
    WikiItemSummary Summary,
    IReadOnlyDictionary<string, string> Attributes,
    IReadOnlyList<string> IngredientsOrSources,
    string Description);

public sealed record WikiSyncResult(
    WikiCategory Category,
    int ItemCount,
    DateTimeOffset UpdatedAt,
    bool FromCache,
    string? LocalizationKey = null);
