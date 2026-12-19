using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using BetterPetitPlanet.Core.DailyTodo;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class DailyRoutinePageViewModel : PageViewModel
{
    private const string CategoryPrefix = "UI.DailyTodo.Category.";
    private const string CustomCategoryKey = CategoryPrefix + "Custom";
    private readonly DailyTodoStore _store;
    private DailyTodoTemplateDocument _template = new();
    private DailyTodoHistoryDocument _history = new();
    private string _currentDateKey = string.Empty;

    public ObservableCollection<DailyTodoItemRow> Items { get; } = [];
    public ObservableCollection<DailyTodoDaySummary> RecentDays { get; } = [];

    [ObservableProperty] private string _newItemTitle = string.Empty;
    [ObservableProperty] private string _newItemCategory = CustomCategoryKey;
    [ObservableProperty] private string _newItemNotes = string.Empty;
    [ObservableProperty] private string _todayHeaderText = string.Empty;
    [ObservableProperty] private string _progressSummary = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statsSummary = string.Empty;
    [ObservableProperty] private bool _hasRecentHistory;
    private (string Key, string? ItemId, string? Title, string? Time)? _action;

    public IReadOnlyList<LocalizedChoice<string>> PresetCategories { get; }

    public string ActionMessage => _action is { } action
        ? Text.Get(action.Key, ("title", action.ItemId is { } id && action.Title is { } title
            ? LocalizeField(id, "Title", title) : string.Empty), ("time", action.Time))
        : string.Empty;

    public DailyRoutinePageViewModel(UILocalization text, AppLifetime lifetime, DailyTodoStore store, WikiUnlockStore unlocks)
        : base(text, lifetime)
    {
        _store = store;
        _unlocks = unlocks;
        unlocks.UnlockChanged += OnUnlockChanged;
        PresetCategories = new[] { "Gathering", "Crafting", "Social", "Shopping", "Exploration", "Custom" }
            .Select(name => CategoryPrefix + name).Select(key => text.Choice(key, key)).ToArray();
        ReloadAll();
    }

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        ReloadAll();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(token))
            if (_currentDateKey != _store.TodayDateKey()) ReloadAll();
    }

    private void ReloadAll()
    {
        _currentDateKey = _store.TodayDateKey();
        RefreshDate();

        _template = _store.LoadTemplate();
        _history = _store.LoadHistory();
        RebuildRows();
        RebuildSummaries();
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        RefreshDate();
        UpdateProgress();
        RebuildSummaries();
        foreach (var row in Items)
            row.RefreshText();
        OnPropertyChanged(nameof(ActionMessage));
    }

    private void RefreshDate() =>
        TodayHeaderText = _store.LocalNow().ToString("yyyy-MM-dd dddd", Text.Culture);

    internal string LocalizeField(string id, string field, string value)
    {
        string key = $"UI.DailyTodo.Task.{id}.{field}";
        return Text.MatchesDefault(key, value) ? Text.Get(key) : value;
    }

    internal string LocalizeCategory(string category)
    {
        foreach (var choice in PresetCategories)
            if (category == choice.Value || Text.MatchesDefault(choice.Value, category))
                return choice.Label;

        string daily = DailyTodoTemplateItem.DefaultCategoryKey;
        return category == daily || Text.MatchesDefault(daily, category) ? Text.Get(daily) : category;
    }

    internal string GetText(string key, params (string Name, object? Value)[] values) => Text.Get(key, values);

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
        RefreshNeighbors();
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
        ProgressSummary = Text.Get("UI.DailyTodo.Progress", ("done", done), ("total", total));
        ProgressPercent = total == 0 ? 0 : Math.Round(done * 100.0 / total, 1);
    }

    private void RebuildSummaries()
    {
        RecentDays.Clear();
        var activeDays = _history.Days.Values
            .Where(day => day.Completions.Count > 0)
            .OrderByDescending(day => day.Date, StringComparer.Ordinal)
            .ToList();

        StatsSummary = Text.Get("UI.DailyTodo.Stats", ("days", activeDays.Count), ("events", _history.Events.Count));

        foreach (var day in activeDays.Take(7))
        {
            var latest = day.Completions.OrderByDescending(c => c.CompletedAt).First().CompletedAt;
            string names = string.Join(Text.Get("UI.ListSeparator"), day.Completions.OrderBy(c => c.CompletedAt)
                .Select(c => LocalizeField(c.ItemId, "Title", c.TitleSnapshot)));
            RecentDays.Add(new DailyTodoDaySummary(
                day.Date,
                Text.Get("UI.DailyTodo.CompletedCount", ("count", day.Completions.Count)),
                Text.Get("UI.DailyTodo.LatestTime", ("time", latest.ToLocalTime().ToString("HH:mm", Text.Culture))),
                names));
        }

        HasRecentHistory = RecentDays.Count > 0;
    }

    internal void ToggleRowCompletion(DailyTodoItemRow row, bool completed)
    {
        if (_currentDateKey != _store.TodayDateKey())
        {
            ReloadAll();
            row = Items.FirstOrDefault(item => item.Id == row.Id) ?? row;
        }
        if (row.HasSettledNeighbors)
        {
            ChangeInteraction(row, null, completed, completed);
            return;
        }
        TryChange(() =>
        {
            _history = _store.SetItemCompleted(_currentDateKey, row.TemplateItem, completed);
            DateTimeOffset? completedAt = null;
            if (completed && _history.Days.TryGetValue(_currentDateKey, out var day))
            {
                completedAt = day.Completions
                    .FirstOrDefault(entry => string.Equals(entry.ItemId, row.Id, StringComparison.OrdinalIgnoreCase))
                    ?.CompletedAt;
            }
            row.ApplyCompletionTimestamp(completedAt);
            UpdateProgress();
            RebuildSummaries();
            SetActionMessage(completed ? "UI.DailyTodo.Completed" : "UI.DailyTodo.Unchecked",
                row.TemplateItem, completedAt?.ToLocalTime().ToString("HH:mm:ss", Text.Culture));
        });
    }

    [RelayCommand]
    private void AddItem()
    {
        string title = (NewItemTitle ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            SetActionMessage("UI.DailyTodo.EnterTitle");
            return;
        }

        TryChange(() =>
        {
            var newItem = new DailyTodoTemplateItem
            {
                Id = $"custom-{Guid.NewGuid():N}"[..15],
                Title = title,
                Category = string.IsNullOrWhiteSpace(NewItemCategory) ? CustomCategoryKey : NewItemCategory.Trim(),
                Notes = (NewItemNotes ?? string.Empty).Trim(),
                Enabled = true
            };
            _template.Items.Add(newItem);
            _store.SaveTemplate(_template);
            _template = _store.LoadTemplate();

            NewItemTitle = string.Empty;
            NewItemNotes = string.Empty;
            RebuildRows();
            SetActionMessage("UI.DailyTodo.Added", newItem);
        });
    }

    [RelayCommand]
    private void RemoveItem(DailyTodoItemRow? row)
    {
        if (row is null)
            return;

        TryChange(() =>
        {
            _template.Items.RemoveAll(item => string.Equals(item.Id, row.Id, StringComparison.OrdinalIgnoreCase));
            _store.SaveTemplate(_template);
            RebuildRows();
            SetActionMessage("UI.DailyTodo.Removed", row.TemplateItem);
        });
    }

    [RelayCommand]
    private void MoveUp(DailyTodoItemRow? row) => MoveItem(row, -1);

    [RelayCommand]
    private void MoveDown(DailyTodoItemRow? row) => MoveItem(row, 1);

    private void MoveItem(DailyTodoItemRow? row, int delta)
    {
        if (row is null)
            return;

        int index = _template.Items.FindIndex(item => string.Equals(item.Id, row.Id, StringComparison.OrdinalIgnoreCase));
        int target = index + delta;
        if (index < 0 || target < 0 || target >= _template.Items.Count)
            return;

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
            _template = _store.ResetToDefaultTemplate();
            RebuildRows();
            SetActionMessage("UI.DailyTodo.ResetDone");
        });
    }

    [RelayCommand]
    private void ReloadFromFile()
    {
        TryChange(() =>
        {
            ReloadAll();
            SetActionMessage("UI.DailyTodo.Reloaded");
        });
    }

    [RelayCommand]
    private void OpenTemplateFolder() => OpenContainingFolder(_store.TemplateFilePath, "UI.DailyTodo.TemplateFolderOpened");

    [RelayCommand]
    private void OpenHistoryFolder() => OpenContainingFolder(_store.HistoryFilePath, "UI.DailyTodo.HistoryFolderOpened");

    private void OpenContainingFolder(string filePath, string statusKey)
    {
        TryChange(() =>
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(filePath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            else if (!string.IsNullOrWhiteSpace(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });

            SetActionMessage(statusKey);
        });
    }

    private void SetActionMessage(string key, DailyTodoTemplateItem? item = null, string? time = null)
    {
        _action = (key, item?.Id, item?.Title, time);
        OnPropertyChanged(nameof(ActionMessage));
    }
}

public sealed partial class DailyTodoItemRow : ObservableObject
{
    private readonly DailyRoutinePageViewModel _owner;
    private bool _suppressNotification;

    public DailyTodoTemplateItem TemplateItem { get; }
    public string Id => TemplateItem.Id;
    public string Title => _owner.LocalizeField(Id, "Title", TemplateItem.Title);
    public string Category => _owner.LocalizeCategory(TemplateItem.Category);
    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);
    public bool IsNeighborInteraction => string.Equals(TemplateItem.ExtensionKind, "NeighborInteraction", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private DateTimeOffset? _completedAt;
    [ObservableProperty] private bool _canMoveUp;
    [ObservableProperty] private bool _canMoveDown;

    public double TitleOpacity => IsCompleted ? 0.58 : 1.0;

    public string CompletedTimeText => CompletedAt is { } ts
        ? _owner.GetText("UI.DailyTodo.CompletedAt", ("time", ts.ToLocalTime().ToString("HH:mm")))
        : _owner.GetText("UI.DailyTodo.Incomplete");

    public string CompletedTooltip => CompletedAt is { } ts
        ? _owner.GetText("UI.DailyTodo.CompletedTooltip", ("time", ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")))
        : _owner.GetText("UI.DailyTodo.CheckTooltip");

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Category));
        OnPropertyChanged(nameof(Notes));
        OnPropertyChanged(nameof(ExtensionBadge));
        OnPropertyChanged(nameof(CompletedTimeText));
        OnPropertyChanged(nameof(CompletedTooltip));
    }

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
            _owner.ToggleRowCompletion(this, value);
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
