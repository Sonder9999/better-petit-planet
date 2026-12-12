using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.DailyTodo;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed partial class DailyRoutinePageViewModel : ObservableObject
{
    private readonly DailyTodoStore _store;
    private DailyTodoTemplateDocument _template = new();
    private DailyTodoHistoryDocument _history = new();
    private string _currentDateKey = string.Empty;
    private string? _editingItemId;

    public ObservableCollection<DailyTodoItemRow> Items { get; } = [];
    public ObservableCollection<DailyTodoDaySummary> RecentDays { get; } = [];

    [ObservableProperty] private string _newItemTitle = string.Empty;
    [ObservableProperty] private string _newItemCategory = "自定义";
    [ObservableProperty] private string _newItemNotes = string.Empty;
    [ObservableProperty] private string _todayHeaderText = string.Empty;
    [ObservableProperty] private string _progressSummary = "已完成 0 / 0";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statsSummary = "累计打卡 0 天";
    [ObservableProperty] private bool _hasRecentHistory;
    [ObservableProperty] private string _actionMessage = string.Empty;
    [ObservableProperty] private bool _isEditing;

    public string PrimaryActionText => IsEditing ? "保存修改" : "添加待办";

    public IReadOnlyList<string> PresetCategories { get; } =
        ["种植与采集", "生活制作", "社交互动", "商店购物", "探索日常", "自定义"];

    public DailyRoutinePageViewModel(DailyTodoStore store)
    {
        _store = store;
        ReloadAll();
    }

    public void OnNavigatedTo()
    {
        ReloadAll();
    }

    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(PrimaryActionText));
    }

    public void ReloadAll()
    {
        _currentDateKey = _store.TodayDateKey();
        var localNow = _store.LocalNow();
        TodayHeaderText = localNow.ToString("yyyy-MM-dd dddd", CultureInfo.GetCultureInfo("zh-CN"));

        _template = _store.LoadTemplate();
        _history = _store.LoadHistory();
        RebuildRows();
        RebuildSummaries();
    }

    private void RebuildRows()
    {
        Items.Clear();
        var todayCompletions = _history.Days.TryGetValue(_currentDateKey, out var todayRecord)
            ? todayRecord.Completions.ToDictionary(entry => entry.ItemId, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DailyTodoCompletionEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in _template.Items.Where(entry => entry.Enabled))
        {
            todayCompletions.TryGetValue(item.Id, out var completion);
            Items.Add(new DailyTodoItemRow(this, item, completion?.CompletedAt));
        }

        UpdateOrderFlags();
        UpdateProgress();
    }

    private void UpdateOrderFlags()
    {
        for (int i = 0; i < Items.Count; i++)
        {
            Items[i].CanMoveUp = i > 0;
            Items[i].CanMoveDown = i < Items.Count - 1;
        }
    }

    private void UpdateProgress()
    {
        int total = Items.Count;
        int done = Items.Count(row => row.IsCompleted);
        ProgressSummary = $"已完成 {done} / {total}";
        ProgressPercent = total == 0 ? 0 : Math.Round(done * 100.0 / total, 1);
    }

    private void RebuildSummaries()
    {
        RecentDays.Clear();
        var activeDays = _history.Days.Values
            .Where(day => day.Completions.Count > 0)
            .OrderByDescending(day => day.Date, StringComparer.Ordinal)
            .ToList();

        StatsSummary = $"累计打卡 {activeDays.Count} 天 · 历史记录 {_history.Events.Count} 条";

        foreach (var day in activeDays.Take(7))
        {
            var latest = day.Completions.OrderByDescending(c => c.CompletedAt).First().CompletedAt;
            string names = string.Join("、", day.Completions.OrderBy(c => c.CompletedAt).Select(c => c.TitleSnapshot));
            RecentDays.Add(new DailyTodoDaySummary(
                day.Date,
                $"{day.Completions.Count} 项完成",
                $"最近 {latest.ToLocalTime():HH:mm}",
                names));
        }

        HasRecentHistory = RecentDays.Count > 0;
    }

    internal void ToggleRowCompletion(DailyTodoItemRow row, bool completed)
    {
        TryChange(() =>
        {
            string latestDateKey = _store.TodayDateKey();
            bool dateChanged = !string.Equals(latestDateKey, _currentDateKey, StringComparison.Ordinal);
            _currentDateKey = latestDateKey;

            _history = _store.SetItemCompleted(_currentDateKey, row.TemplateItem, completed);
            DateTimeOffset? completedAt = null;
            if (completed && _history.Days.TryGetValue(_currentDateKey, out var day))
            {
                completedAt = day.Completions
                    .FirstOrDefault(entry => string.Equals(entry.ItemId, row.Id, StringComparison.OrdinalIgnoreCase))
                    ?.CompletedAt;
            }

            if (dateChanged)
            {
                TodayHeaderText = _store.LocalNow().ToString("yyyy-MM-dd dddd", CultureInfo.GetCultureInfo("zh-CN"));
                RebuildRows();
            }
            else
            {
                row.ApplyCompletionTimestamp(completedAt);
                UpdateProgress();
            }

            RebuildSummaries();
            ActionMessage = completed
                ? $"已记录「{row.Title}」完成于 {completedAt?.ToLocalTime():HH:mm:ss}"
                : $"已取消今日「{row.Title}」的完成标记";
        });
    }

    [RelayCommand]
    private void AddOrSaveItem()
    {
        string title = (NewItemTitle ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            ActionMessage = "请先输入待办名称。";
            return;
        }

        string category = string.IsNullOrWhiteSpace(NewItemCategory) ? "自定义" : NewItemCategory.Trim();
        string notes = (NewItemNotes ?? string.Empty).Trim();

        TryChange(() =>
        {
            if (IsEditing && !string.IsNullOrWhiteSpace(_editingItemId))
            {
                int index = _template.Items.FindIndex(item =>
                    string.Equals(item.Id, _editingItemId, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    _template.Items[index] = _template.Items[index] with
                    {
                        Title = title,
                        Category = category,
                        Notes = notes
                    };
                    _store.SaveTemplate(_template);
                    _template = _store.LoadTemplate();
                    ClearEditState();
                    RebuildRows();
                    ActionMessage = $"已更新待办「{title}」并保存到模板配置。";
                    return;
                }

                ClearEditState();
            }

            var newItem = new DailyTodoTemplateItem
            {
                Id = $"custom-{Guid.NewGuid():N}"[..15],
                Title = title,
                Category = category,
                Notes = notes,
                Enabled = true
            };
            _template.Items.Add(newItem);
            _store.SaveTemplate(_template);
            _template = _store.LoadTemplate();

            NewItemTitle = string.Empty;
            NewItemNotes = string.Empty;
            RebuildRows();
            ActionMessage = $"已添加待办「{title}」并保存到模板配置。";
        });
    }

    [RelayCommand]
    private void BeginEditItem(DailyTodoItemRow? row)
    {
        if (row is null)
        {
            return;
        }

        _editingItemId = row.Id;
        NewItemTitle = row.Title;
        NewItemCategory = PresetCategories.Contains(row.Category) ? row.Category : "自定义";
        NewItemNotes = row.Notes;
        IsEditing = true;
        ActionMessage = $"正在编辑「{row.Title}」，修改后点击「保存修改」。";
    }

    [RelayCommand]
    private void CancelEdit()
    {
        ClearEditState();
        ActionMessage = "已取消编辑。";
    }

    [RelayCommand]
    private void RemoveItem(DailyTodoItemRow? row)
    {
        if (row is null)
        {
            return;
        }

        TryChange(() =>
        {
            _template.Items.RemoveAll(item => string.Equals(item.Id, row.Id, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(_editingItemId, row.Id, StringComparison.OrdinalIgnoreCase))
            {
                ClearEditState();
            }

            _store.SaveTemplate(_template);
            RebuildRows();
            ActionMessage = $"已从模板中移除「{row.Title}」（历史打卡记录仍会保留）。";
        });
    }

    [RelayCommand]
    private void MoveUp(DailyTodoItemRow? row) => MoveItem(row, -1);

    [RelayCommand]
    private void MoveDown(DailyTodoItemRow? row) => MoveItem(row, 1);

    private void MoveItem(DailyTodoItemRow? row, int delta)
    {
        if (row is null)
        {
            return;
        }

        int index = _template.Items.FindIndex(item => string.Equals(item.Id, row.Id, StringComparison.OrdinalIgnoreCase));
        int target = index + delta;
        if (index < 0 || target < 0 || target >= _template.Items.Count)
        {
            return;
        }

        TryChange(() =>
        {
            var item = _template.Items[index];
            _template.Items.RemoveAt(index);
            _template.Items.Insert(target, item);
            _store.SaveTemplate(_template);
            RebuildRows();
        });
    }

    [RelayCommand]
    private void ResetDefaultTemplate()
    {
        TryChange(() =>
        {
            ClearEditState();
            _template = _store.ResetToDefaultTemplate();
            RebuildRows();
            ActionMessage = "已恢复为默认 10 项每日待办模板（历史打卡记录未受影响）。";
        });
    }

    [RelayCommand]
    private void ReloadFromFile()
    {
        TryChange(() =>
        {
            ClearEditState();
            ReloadAll();
            ActionMessage = "已重新读取本地每日待办模板与历史记录。";
        });
    }

    [RelayCommand]
    private void OpenTemplateFolder() => OpenContainingFolder(_store.TemplateFilePath, "模板配置目录");

    [RelayCommand]
    private void OpenHistoryFolder() => OpenContainingFolder(_store.HistoryFilePath, "历史记录目录");

    private void OpenContainingFolder(string filePath, string label)
    {
        TryChange(() =>
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            }
            else if (!string.IsNullOrWhiteSpace(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }

            ActionMessage = $"已打开{label}。";
        });
    }

    private void ClearEditState()
    {
        _editingItemId = null;
        IsEditing = false;
        NewItemTitle = string.Empty;
        NewItemCategory = "自定义";
        NewItemNotes = string.Empty;
    }

    private void TryChange(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            ActionMessage = $"操作失败：{ex.Message}";
        }
    }
}

public sealed partial class DailyTodoItemRow : ObservableObject
{
    private readonly DailyRoutinePageViewModel _owner;
    private bool _suppressNotification;

    public DailyTodoTemplateItem TemplateItem { get; }
    public string Id => TemplateItem.Id;
    public string Title => TemplateItem.Title;
    public string Category => TemplateItem.Category;
    public string Notes => TemplateItem.Notes;
    public bool HasNotes => !string.IsNullOrWhiteSpace(TemplateItem.Notes);
    public bool IsExtensible => !string.IsNullOrWhiteSpace(TemplateItem.ExtensionKind);
    public string ExtensionBadge => TemplateItem.ExtensionKind == "NeighborInteraction" ? "预留友邻联动" : string.Empty;

    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private DateTimeOffset? _completedAt;
    [ObservableProperty] private bool _canMoveUp;
    [ObservableProperty] private bool _canMoveDown;

    public double TitleOpacity => IsCompleted ? 0.58 : 1.0;

    public string CompletedTimeText => CompletedAt is { } ts
        ? $"{ts.ToLocalTime():HH:mm} 完成"
        : "未完成";

    public string CompletedTooltip => CompletedAt is { } ts
        ? $"今日完成时间：{ts.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
        : "点击勾选记录今日完成时间";

    public DailyTodoItemRow(DailyRoutinePageViewModel owner, DailyTodoTemplateItem item, DateTimeOffset? completedAt)
    {
        _owner = owner;
        TemplateItem = item;
        _suppressNotification = true;
        _isCompleted = completedAt.HasValue;
        _completedAt = completedAt;
        _suppressNotification = false;
    }

    partial void OnIsCompletedChanged(bool value)
    {
        OnPropertyChanged(nameof(TitleOpacity));
        if (!_suppressNotification)
        {
            _owner.ToggleRowCompletion(this, value);
        }
    }

    partial void OnCompletedAtChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(CompletedTimeText));
        OnPropertyChanged(nameof(CompletedTooltip));
    }

    internal void ApplyCompletionTimestamp(DateTimeOffset? timestamp)
    {
        _suppressNotification = true;
        IsCompleted = timestamp.HasValue;
        CompletedAt = timestamp;
        _suppressNotification = false;
        OnPropertyChanged(nameof(TitleOpacity));
        OnPropertyChanged(nameof(CompletedTimeText));
        OnPropertyChanged(nameof(CompletedTooltip));
    }
}

public sealed record DailyTodoDaySummary(string Date, string CountText, string LatestTimeText, string CompletedItemsSummary);
