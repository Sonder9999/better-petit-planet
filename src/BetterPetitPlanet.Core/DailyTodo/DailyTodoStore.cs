using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Core.DailyTodo;

public sealed class DailyTodoStore
{
    private static readonly JsonSerializerOptions JSONOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AppPathResolver _paths;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public string TemplateFilePath => _paths.ConfigPath("daily_todo_template.json");
    public string ExampleTemplateFilePath => _paths.AssetPath("Data/daily_todo_template.example.json");
    public string HistoryFilePath => _paths.StatePath("daily_todo_history.json");

    public DailyTodoStore(AppPathResolver paths, TimeProvider? clock = null)
    {
        _paths = paths;
        _clock = clock ?? TimeProvider.System;
    }

    public string TodayDateKey() => _clock.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public DateTimeOffset LocalNow() => _clock.GetLocalNow();

    public DailyTodoTemplateDocument LoadTemplate()
    {
        lock (_gate)
        {
            if (TryReadJSON<DailyTodoTemplateDocument>(TemplateFilePath) is { Items: not null } existing)
                return NormalizeTemplate(existing);

            var initial = LoadDefaultTemplate();
            WriteJSONAtomic(TemplateFilePath, initial);
            return initial;
        }
    }

    public DailyTodoTemplateDocument ResetToDefaultTemplate()
    {
        lock (_gate)
        {
            var initial = LoadDefaultTemplate();
            WriteJSONAtomic(TemplateFilePath, initial);
            return initial;
        }
    }

    public void SaveTemplate(DailyTodoTemplateDocument document)
    {
        lock (_gate)
        {
            WriteJSONAtomic(TemplateFilePath, NormalizeTemplate(document));
        }
    }

    public DailyTodoHistoryDocument LoadHistory()
    {
        lock (_gate)
        {
            return TryReadJSON<DailyTodoHistoryDocument>(HistoryFilePath) ?? new DailyTodoHistoryDocument();
        }
    }

    public DailyTodoHistoryDocument SetItemCompleted(string dateKey, DailyTodoTemplateItem item, bool completed)
    {
        lock (_gate)
        {
            var history = TryReadJSON<DailyTodoHistoryDocument>(HistoryFilePath) ?? new DailyTodoHistoryDocument();
            if (!history.Days.TryGetValue(dateKey, out var day))
            {
                day = new DailyTodoDayRecord { Date = dateKey, Completions = [] };
                history.Days[dateKey] = day;
            }

            ApplyCompletion(history, day, item, completed);
            WriteJSONAtomic(HistoryFilePath, history);
            return history;
        }
    }

    // Update the day's checkboxes and their parent in one atomic file replacement.
    // With no edit, reconcile the parent after a change to the settled roster.
    public DailyTodoHistoryDocument SyncNeighborInteractions(string dateKey, DailyTodoTemplateItem item,
        IReadOnlyCollection<string> settled, string? slug = null, bool? talked = null, bool? gifted = null)
    {
        lock (_gate)
        {
            var history = LoadHistory();
            var day = history.Days.GetValueOrDefault(dateKey) ?? new DailyTodoDayRecord { Date = dateKey };
            var progress = new Dictionary<string, DailyTodoNeighborProgress>(day.NeighborInteractions ?? [], StringComparer.OrdinalIgnoreCase);
            day = day with { NeighborInteractions = progress };
            bool changed = false;
            foreach (string key in settled)
            {
                if (slug is not null && !key.Equals(slug, StringComparison.OrdinalIgnoreCase)) continue;
                var old = progress.GetValueOrDefault(key) ?? new(false, false);
                var next = new DailyTodoNeighborProgress(talked ?? old.Talked, gifted ?? old.Gifted);
                if (next == old) continue;
                changed = true;
                if (next.Talked || next.Gifted) progress[key] = next;
                else progress.Remove(key);
            }

            bool done = settled.Count > 0 && settled.All(key => progress.GetValueOrDefault(key) is { Talked: true, Gifted: true });
            bool wasDone = day.Completions.Any(entry => entry.ItemId.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
            if (done != wasDone && (settled.Count > 0 || progress.Count > 0))
            {
                ApplyCompletion(history, day, item, done);
                changed = true;
            }
            if (changed || history.Days.ContainsKey(dateKey)) history.Days[dateKey] = day;
            if (changed) WriteJSONAtomic(HistoryFilePath, history);
            return history;
        }
    }

    private void ApplyCompletion(DailyTodoHistoryDocument history, DailyTodoDayRecord day, DailyTodoTemplateItem item, bool completed)
    {
        var now = _clock.GetLocalNow();
        day.Completions.RemoveAll(entry => string.Equals(entry.ItemId, item.Id, StringComparison.OrdinalIgnoreCase));

        if (completed)
        {
            day.Completions.Add(new DailyTodoCompletionEntry
            {
                ItemId = item.Id,
                TitleSnapshot = item.Title,
                CategorySnapshot = item.Category,
                CompletedAt = now
            });
        }

        history.Events.Add(new DailyTodoEventRecord
        {
            Date = day.Date,
            ItemId = item.Id,
            Title = item.Title,
            Action = completed ? "completed" : "unchecked",
            Timestamp = now
        });
    }

    public DailyTodoTemplateDocument LoadDefaultTemplate()
    {
        if (TryReadJSON<DailyTodoTemplateDocument>(ExampleTemplateFilePath) is { Items.Count: > 0 } fromExample)
            return NormalizeTemplate(fromExample);

        return CreateBuiltInDefaultTemplate();
    }

    public static DailyTodoTemplateDocument CreateBuiltInDefaultTemplate()
    {
        using var stream = typeof(DailyTodoStore).Assembly.GetManifestResourceStream("DailyTodo.DefaultTemplate.json")!;
        return JsonSerializer.Deserialize<DailyTodoTemplateDocument>(stream, JSONOptions)!;
    }

    private static DailyTodoTemplateDocument NormalizeTemplate(DailyTodoTemplateDocument document)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<DailyTodoTemplateItem>(document.Items.Count);
        foreach (var item in document.Items)
        {
            string title = (item.Title ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(title))
                continue;

            string id = string.IsNullOrWhiteSpace(item.Id)
                ? $"custom-{Guid.NewGuid():N}"[..15]
                : item.Id.Trim();
            while (!seen.Add(id))
                id = $"{id}-{Guid.NewGuid():N}"[..Math.Min(24, id.Length + 5)];

            normalized.Add(item with
            {
                Id = id,
                Title = title,
                Category = string.IsNullOrWhiteSpace(item.Category) ? DailyTodoTemplateItem.DefaultCategoryKey : item.Category.Trim(),
                Notes = (item.Notes ?? string.Empty).Trim()
            });
        }

        return document with
        {
            SchemaVersion = DailyTodoTemplateDocument.CurrentSchemaVersion,
            Items = normalized
        };
    }

    private static T? TryReadJSON<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonSerializer.Deserialize<T>(stream, JSONOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteJSONAtomic<T>(string path, T payload)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, JSONOptions));
        File.Move(temp, path, overwrite: true);
    }
}
