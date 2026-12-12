using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DailyTodo;

public sealed class DailyTodoStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string? _baseRoot;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public string TemplateFilePath => AppPathResolver.ConfigPath("daily_todo_template.json", _baseRoot);
    public string ExampleTemplateFilePath => AppPathResolver.AssetFilePath("Data/daily_todo_template.example.json", _baseRoot);
    public string HistoryFilePath => AppPathResolver.StatePath("daily_todo_history.json", _baseRoot);

    public DailyTodoStore(string? baseRoot = null, TimeProvider? clock = null)
    {
        _baseRoot = string.IsNullOrWhiteSpace(baseRoot) ? null : Path.GetFullPath(baseRoot);
        _clock = clock ?? TimeProvider.System;
    }

    public string TodayDateKey() => _clock.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public DateTimeOffset LocalNow() => _clock.GetLocalNow();

    public DailyTodoTemplateDocument LoadTemplate()
    {
        lock (_gate)
        {
            if (TryReadJson<DailyTodoTemplateDocument>(TemplateFilePath) is { Items: not null } existing)
            {
                return NormalizeTemplate(existing);
            }

            var initial = LoadDefaultTemplate();
            WriteJsonAtomic(TemplateFilePath, initial);
            return initial;
        }
    }

    public DailyTodoTemplateDocument ResetToDefaultTemplate()
    {
        lock (_gate)
        {
            var initial = LoadDefaultTemplate();
            WriteJsonAtomic(TemplateFilePath, initial);
            return initial;
        }
    }

    public void SaveTemplate(DailyTodoTemplateDocument document)
    {
        lock (_gate)
        {
            WriteJsonAtomic(TemplateFilePath, NormalizeTemplate(document));
        }
    }

    public DailyTodoHistoryDocument LoadHistory()
    {
        lock (_gate)
        {
            return TryReadJson<DailyTodoHistoryDocument>(HistoryFilePath) ?? new DailyTodoHistoryDocument();
        }
    }

    public DailyTodoHistoryDocument SetItemCompleted(string dateKey, DailyTodoTemplateItem item, bool completed)
    {
        lock (_gate)
        {
            var history = TryReadJson<DailyTodoHistoryDocument>(HistoryFilePath) ?? new DailyTodoHistoryDocument();
            if (!history.Days.TryGetValue(dateKey, out var day))
            {
                day = new DailyTodoDayRecord { Date = dateKey, Completions = [] };
                history.Days[dateKey] = day;
            }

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
                Date = dateKey,
                ItemId = item.Id,
                Title = item.Title,
                Action = completed ? "completed" : "unchecked",
                Timestamp = now
            });

            WriteJsonAtomic(HistoryFilePath, history);
            return history;
        }
    }

    public DailyTodoTemplateDocument LoadDefaultTemplate()
    {
        if (TryReadJson<DailyTodoTemplateDocument>(ExampleTemplateFilePath) is { Items.Count: > 0 } fromExample)
        {
            return NormalizeTemplate(fromExample);
        }

        return CreateBuiltInDefaultTemplate();
    }

    public static DailyTodoTemplateDocument CreateBuiltInDefaultTemplate()
    {
        return new DailyTodoTemplateDocument
        {
            SchemaVersion = DailyTodoTemplateDocument.CurrentSchemaVersion,
            Description = "BetterPetitPlanet 每日待办模板。支持自定义增删改与排序，历史打卡记录自动保存于 data/state/daily_todo_history.json。",
            Items =
            [
                new DailyTodoTemplateItem { Id = "harvest-flowers", Title = "收花", Category = "种植与采集", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem { Id = "water-flowers", Title = "给花浇水", Category = "种植与采集", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem { Id = "chop-trees", Title = "砍树", Category = "种植与采集", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem { Id = "farm-crops", Title = "收菜种地", Category = "种植与采集", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem { Id = "cook-dishes", Title = "做料理", Category = "生活制作", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem
                {
                    Id = "neighbor-talk-gift",
                    Title = "友邻对话送礼",
                    Category = "社交互动",
                    Notes = "后续可拓展至各友邻今日对话与送礼明细（预留友邻图鉴联动）",
                    ExtensionKind = "NeighborInteraction",
                    Enabled = true
                },
                new DailyTodoTemplateItem { Id = "tv-shopping", Title = "电视购物", Category = "商店购物", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem { Id = "glenn-shop", Title = "格连商店购买", Category = "商店购物", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem { Id = "starsea-travel", Title = "星海旅行", Category = "探索日常", Notes = string.Empty, Enabled = true },
                new DailyTodoTemplateItem { Id = "neighborhood-daily", Title = "街区日常任务", Category = "探索日常", Notes = string.Empty, Enabled = true }
            ]
        };
    }

    private static DailyTodoTemplateDocument NormalizeTemplate(DailyTodoTemplateDocument document)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<DailyTodoTemplateItem>(document.Items.Count);
        foreach (var item in document.Items)
        {
            string title = (item.Title ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            string id = string.IsNullOrWhiteSpace(item.Id)
                ? $"custom-{Guid.NewGuid():N}"[..15]
                : item.Id.Trim();
            while (!seen.Add(id))
            {
                id = $"{id}-{Guid.NewGuid():N}"[..Math.Min(24, id.Length + 5)];
            }

            normalized.Add(item with
            {
                Id = id,
                Title = title,
                Category = string.IsNullOrWhiteSpace(item.Category) ? DailyTodoTemplateItem.DefaultCategory : item.Category.Trim(),
                Notes = (item.Notes ?? string.Empty).Trim()
            });
        }

        return document with
        {
            SchemaVersion = DailyTodoTemplateDocument.CurrentSchemaVersion,
            Items = normalized
        };
    }

    private static T? TryReadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteJsonAtomic<T>(string path, T payload)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }
}
