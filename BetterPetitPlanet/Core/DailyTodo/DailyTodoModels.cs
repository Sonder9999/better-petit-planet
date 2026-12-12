using System;
using System.Collections.Generic;
using System.Text.Json;

namespace BetterPetitPlanet.Core.DailyTodo;

public sealed record DailyTodoTemplateDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string? Description { get; init; }
    public List<DailyTodoTemplateItem> Items { get; init; } = [];
}

public sealed record DailyTodoTemplateItem
{
    public const string DefaultCategory = "日常";

    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Category { get; init; } = DefaultCategory;
    public string Notes { get; init; } = string.Empty;

    /// <summary>
    /// Reserved extension kind for future integrations (e.g. "NeighborInteraction" for per-neighbor talk/gift tracking).
    /// </summary>
    public string? ExtensionKind { get; init; }
    public bool Enabled { get; init; } = true;
    public Dictionary<string, JsonElement>? Metadata { get; init; }
}

public sealed record DailyTodoHistoryDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Keyed by local date "yyyy-MM-dd".</summary>
    public Dictionary<string, DailyTodoDayRecord> Days { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Append-only completion/uncheck events for future time-series analytics.</summary>
    public List<DailyTodoEventRecord> Events { get; init; } = [];
}

public sealed record DailyTodoDayRecord
{
    public string Date { get; init; } = string.Empty;
    public List<DailyTodoCompletionEntry> Completions { get; init; } = [];

    /// <summary>
    /// Per-neighbor daily chat/gift progress, keyed by neighbor slug (case-insensitive).
    /// Nullable for backward compatibility with existing daily_todo_history.json files.
    /// </summary>
    public Dictionary<string, DailyTodoNeighborProgress>? NeighborInteractions { get; init; }
}

public sealed record DailyTodoNeighborProgress
{
    public string NeighborSlug { get; init; } = string.Empty;
    public string NeighborName { get; init; } = string.Empty;
    public bool Talked { get; init; }
    public DateTimeOffset? TalkedAt { get; init; }
    public bool Gifted { get; init; }
    public DateTimeOffset? GiftedAt { get; init; }
}

public sealed record DailyTodoCompletionEntry
{
    public string ItemId { get; init; } = string.Empty;
    public string TitleSnapshot { get; init; } = string.Empty;
    public string CategorySnapshot { get; init; } = string.Empty;
    public DateTimeOffset CompletedAt { get; init; }

    /// <summary>Reserved structured payload for future extensions (e.g. per-neighbor talk/gift details).</summary>
    public Dictionary<string, JsonElement>? Details { get; init; }
}

public sealed record DailyTodoEventRecord
{
    public string Date { get; init; } = string.Empty;
    public string ItemId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Action { get; init; } = "completed";
    public DateTimeOffset Timestamp { get; init; }
}
