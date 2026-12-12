using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.DailyTodo;
using BetterPetitPlanet.Core.DataSources.Gameta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed partial class DailyRoutinePageViewModel : ObservableObject
{
    private readonly DailyTodoStore _store;
    private readonly WikiUnlockStore? _unlockStore;
    private readonly Dictionary<string, bool> _expandedStateByItemId = new(StringComparer.OrdinalIgnoreCase);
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

    public DailyRoutinePageViewModel(DailyTodoStore store, WikiUnlockStore? unlockStore = null)
    {
        _store = store;
        _unlockStore = unlockStore;
        if (_unlockStore is not null)
        {
            _unlockStore.UnlockChanged += OnWikiUnlockChanged;
        }
        ReloadAll();
    }

    private void OnWikiUnlockChanged(string kind, string key, bool unlocked)
    {
        if (!string.Equals(kind, "neighbor", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(RefreshNeighborInteractionRows);
        }
        else
        {
            RefreshNeighborInteractionRows();
        }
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
        _history.Days.TryGetValue(_currentDateKey, out var todayRecord);
        var todayCompletions = todayRecord is not null
            ? todayRecord.Completions.ToDictionary(entry => entry.ItemId, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DailyTodoCompletionEntry>(StringComparer.OrdinalIgnoreCase);

        var settledNeighbors = _unlockStore?.GetSettledNeighborsSnapshot() ?? [];
        var todayInteractions = todayRecord?.NeighborInteractions is not null
            ? new Dictionary<string, DailyTodoNeighborProgress>(todayRecord.NeighborInteractions, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DailyTodoNeighborProgress>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in _template.Items.Where(entry => entry.Enabled))
        {
            todayCompletions.TryGetValue(item.Id, out var completion);
            var row = new DailyTodoItemRow(this, item, completion?.CompletedAt);
            if (row.IsNeighborInteraction)
            {
                bool defaultExpanded = _expandedStateByItemId.TryGetValue(row.Id, out bool savedExpanded)
                    ? savedExpanded
                    : settledNeighbors.Count > 0;
                row.LoadSettledNeighbors(settledNeighbors, todayInteractions, defaultExpanded);
            }
            Items.Add(row);
        }

        UpdateOrderFlags();
        UpdateProgress();
    }

    public void RefreshNeighborInteractionRows()
    {
        _currentDateKey = _store.TodayDateKey();
        _history = _store.LoadHistory();
        _history.Days.TryGetValue(_currentDateKey, out var todayRecord);

        var settledNeighbors = _unlockStore?.GetSettledNeighborsSnapshot() ?? [];
        var todayInteractions = todayRecord?.NeighborInteractions is not null
            ? new Dictionary<string, DailyTodoNeighborProgress>(todayRecord.NeighborInteractions, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DailyTodoNeighborProgress>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in Items.Where(r => r.IsNeighborInteraction))
        {
            bool expanded = _expandedStateByItemId.TryGetValue(row.Id, out bool savedExpanded)
                ? savedExpanded
                : settledNeighbors.Count > 0;
            row.LoadSettledNeighbors(settledNeighbors, todayInteractions, expanded);
        }
    }

    internal void RecordRowExpandedState(string itemId, bool expanded)
    {
        _expandedStateByItemId[itemId] = expanded;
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

            if (row.IsNeighborInteraction && row.SettledNeighbors.Count > 0)
            {
                _store.SetBatchNeighborInteractions(
                    _currentDateKey,
                    row.SettledNeighbors.Select(n => (n.NeighborSlug, n.NeighborName)),
                    completed);
                foreach (var child in row.SettledNeighbors)
                {
                    child.SyncSilent(completed, completed);
                }
            }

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
                if (row.IsNeighborInteraction)
                {
                    row.NotifyNeighborSummaryChanged();
                }
                UpdateProgress();
            }

            RebuildSummaries();
            ActionMessage = completed
                ? $"已记录「{row.Title}」完成于 {completedAt?.ToLocalTime():HH:mm:ss}"
                : $"已取消今日「{row.Title}」的完成标记";
        });
    }

    internal void ToggleNeighborInteraction(DailyTodoItemRow parentRow, DailyTodoNeighborRow neighborRow)
    {
        TryChange(() =>
        {
            string latestDateKey = _store.TodayDateKey();
            bool dateChanged = !string.Equals(latestDateKey, _currentDateKey, StringComparison.Ordinal);
            _currentDateKey = latestDateKey;

            _history = _store.SetNeighborInteraction(
                _currentDateKey,
                neighborRow.NeighborSlug,
                neighborRow.NeighborName,
                neighborRow.Talked,
                neighborRow.Gifted);

            bool allDone = parentRow.SettledNeighbors.Count > 0
                           && parentRow.SettledNeighbors.All(n => n.Talked && n.Gifted);

            if (allDone != parentRow.IsCompleted)
            {
                _history = _store.SetItemCompleted(_currentDateKey, parentRow.TemplateItem, allDone);
                DateTimeOffset? completedAt = null;
                if (allDone && _history.Days.TryGetValue(_currentDateKey, out var day))
                {
                    completedAt = day.Completions
                        .FirstOrDefault(entry => string.Equals(entry.ItemId, parentRow.Id, StringComparison.OrdinalIgnoreCase))
                        ?.CompletedAt;
                }

                if (!dateChanged)
                {
                    parentRow.ApplyCompletionTimestamp(completedAt);
                    UpdateProgress();
                }
            }

            if (dateChanged)
            {
                TodayHeaderText = _store.LocalNow().ToString("yyyy-MM-dd dddd", CultureInfo.GetCultureInfo("zh-CN"));
                RebuildRows();
            }
            else
            {
                parentRow.NotifyNeighborSummaryChanged();
            }

            RebuildSummaries();
            ActionMessage = $"已更新「{neighborRow.NeighborName}」今日进度（对话：{(neighborRow.Talked ? "已完成" : "未完成")}，送礼：{(neighborRow.Gifted ? "已完成" : "未完成")}）";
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
    public bool IsNeighborInteraction => string.Equals(TemplateItem.ExtensionKind, "NeighborInteraction", StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<DailyTodoNeighborRow> SettledNeighbors { get; } = [];

    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private DateTimeOffset? _completedAt;
    [ObservableProperty] private bool _canMoveUp;
    [ObservableProperty] private bool _canMoveDown;
    [ObservableProperty] private bool _isNeighborsExpanded;

    public bool HasSettledNeighbors => SettledNeighbors.Count > 0;
    public bool ShowNeighborsPanel => IsNeighborInteraction && HasSettledNeighbors && IsNeighborsExpanded;
    public string ExpandToggleText => IsNeighborsExpanded ? "收起明细" : "展开明细";

    public string ExtensionBadge
    {
        get
        {
            if (!IsNeighborInteraction)
            {
                return string.Empty;
            }

            return SettledNeighbors.Count > 0
                ? $"已入驻 {SettledNeighbors.Count} 位"
                : "未标记入驻友邻";
        }
    }

    public string DisplayNotes
    {
        get
        {
            if (!IsNeighborInteraction)
            {
                return TemplateItem.Notes;
            }

            if (SettledNeighbors.Count == 0)
            {
                return "请在「友邻图鉴」标记当前星球已入驻友邻";
            }

            int total = SettledNeighbors.Count;
            int talked = SettledNeighbors.Count(n => n.Talked);
            int gifted = SettledNeighbors.Count(n => n.Gifted);
            return $"对话 {talked}/{total} · 送礼 {gifted}/{total}";
        }
    }

    public bool HasDisplayNotes => !string.IsNullOrWhiteSpace(DisplayNotes);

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

    [RelayCommand]
    private void ToggleNeighborsExpanded()
    {
        IsNeighborsExpanded = !IsNeighborsExpanded;
        _owner.RecordRowExpandedState(Id, IsNeighborsExpanded);
    }

    internal void LoadSettledNeighbors(
        IReadOnlyList<SettledNeighborInfo> settledNeighbors,
        IReadOnlyDictionary<string, DailyTodoNeighborProgress> todayInteractions,
        bool expanded)
    {
        SettledNeighbors.Clear();
        foreach (var info in settledNeighbors)
        {
            todayInteractions.TryGetValue(info.Slug, out var progress);
            SettledNeighbors.Add(new DailyTodoNeighborRow(
                _owner,
                this,
                info.Slug,
                info.Name,
                info.Nickname,
                info.ArtUrl,
                progress?.Talked ?? false,
                progress?.Gifted ?? false));
        }

        IsNeighborsExpanded = expanded && SettledNeighbors.Count > 0;
        NotifyNeighborSummaryChanged();
    }

    internal void NotifyNeighborSummaryChanged()
    {
        OnPropertyChanged(nameof(HasSettledNeighbors));
        OnPropertyChanged(nameof(ShowNeighborsPanel));
        OnPropertyChanged(nameof(ExpandToggleText));
        OnPropertyChanged(nameof(ExtensionBadge));
        OnPropertyChanged(nameof(DisplayNotes));
        OnPropertyChanged(nameof(HasDisplayNotes));
    }

    partial void OnIsNeighborsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowNeighborsPanel));
        OnPropertyChanged(nameof(ExpandToggleText));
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

public sealed partial class DailyTodoNeighborRow : ObservableObject
{
    private readonly DailyRoutinePageViewModel _owner;
    private readonly DailyTodoItemRow _parentRow;
    private bool _suppressNotification;

    public string NeighborSlug { get; }
    public string NeighborName { get; }
    public string Nickname { get; }
    public string ArtUrl { get; }
    public bool HasNickname => !string.IsNullOrWhiteSpace(Nickname);
    public bool HasArtUrl => !string.IsNullOrWhiteSpace(ArtUrl);

    [ObservableProperty] private bool _talked;
    [ObservableProperty] private bool _gifted;

    public bool IsAllDone => Talked && Gifted;
    public double RowOpacity => IsAllDone ? 0.68 : 1.0;

    public DailyTodoNeighborRow(
        DailyRoutinePageViewModel owner,
        DailyTodoItemRow parentRow,
        string slug,
        string name,
        string nickname,
        string artUrl,
        bool talked,
        bool gifted)
    {
        _owner = owner;
        _parentRow = parentRow;
        NeighborSlug = slug;
        NeighborName = name;
        Nickname = nickname;
        ArtUrl = artUrl;
        _suppressNotification = true;
        _talked = talked;
        _gifted = gifted;
        _suppressNotification = false;
    }

    internal void SyncSilent(bool talked, bool gifted)
    {
        _suppressNotification = true;
        Talked = talked;
        Gifted = gifted;
        _suppressNotification = false;
        OnPropertyChanged(nameof(IsAllDone));
        OnPropertyChanged(nameof(RowOpacity));
    }

    partial void OnTalkedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAllDone));
        OnPropertyChanged(nameof(RowOpacity));
        if (!_suppressNotification)
        {
            _owner.ToggleNeighborInteraction(_parentRow, this);
        }
    }

    partial void OnGiftedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAllDone));
        OnPropertyChanged(nameof(RowOpacity));
        if (!_suppressNotification)
        {
            _owner.ToggleNeighborInteraction(_parentRow, this);
        }
    }
}

public sealed record DailyTodoDaySummary(string Date, string CountText, string LatestTimeText, string CompletedItemsSummary);
