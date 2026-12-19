using System.Windows.Threading;
using BetterPetitPlanet.Core.DailyTodo;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class DailyRoutinePageViewModel
{
    private readonly WikiUnlockStore _unlocks;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private void OnUnlockChanged(string kind, string key, bool settled)
    {
        if (kind != "neighbor") return;
        if (!_dispatcher.CheckAccess()) _dispatcher.InvokeAsync(RefreshNeighbors);
        else RefreshNeighbors();
    }

    private void RefreshNeighbors()
    {
        if (_currentDateKey != _store.TodayDateKey())
        {
            ReloadAll();
            return;
        }

        foreach (var row in Items.Where(item => item.IsNeighborInteraction))
            ChangeInteraction(row, null, null, null);
        UpdateProgress();
    }

    internal void ChangeInteraction(DailyTodoItemRow row, string? slug, bool? talked, bool? gifted)
    {
        if (_currentDateKey != _store.TodayDateKey())
        {
            ReloadAll();
            row = Items.FirstOrDefault(item => item.Id == row.Id) ?? row;
        }

        var roster = _unlocks.GetSettledNeighborsSnapshot();
        TryChange(() => _history = _store.SyncNeighborInteractions(_currentDateKey, row.TemplateItem,
            roster.Select(n => n.Slug).ToArray(), slug, talked, gifted));
        var day = _history.Days.GetValueOrDefault(_currentDateKey);
        row.LoadNeighbors(roster, day);
        row.ApplyCompletionTimestamp(day?.Completions.FirstOrDefault(entry =>
            entry.ItemId.Equals(row.Id, StringComparison.OrdinalIgnoreCase))?.CompletedAt);
        UpdateProgress();
        RebuildSummaries();
    }
}

public sealed partial class DailyTodoItemRow
{
    public IReadOnlyList<DailyTodoNeighborRow> SettledNeighbors { get; private set; } = [];
    public bool HasSettledNeighbors => SettledNeighbors.Count > 0;
    [ObservableProperty] private bool _isNeighborsExpanded = true;
    public string ExtensionBadge => HasSettledNeighbors
        ? _owner.GetText("UI.Neighbors.SettledCount", ("count", SettledNeighbors.Count))
        : _owner.GetText("UI.Neighbors.EmptyRoster");
    public string Notes => !IsNeighborInteraction ? _owner.LocalizeField(Id, "Notes", TemplateItem.Notes)
        : !HasSettledNeighbors ? _owner.GetText("UI.DailyTodo.MarkNeighbors")
        : _owner.GetText("UI.DailyTodo.NeighborProgress", ("talk", SettledNeighbors.Count(n => n.Talked)),
            ("gift", SettledNeighbors.Count(n => n.Gifted)), ("total", SettledNeighbors.Count));

    internal void LoadNeighbors(IReadOnlyList<SettledNeighborInfo> roster, DailyTodoDayRecord? day)
    {
        if (!SettledNeighbors.Select(row => row.Profile).SequenceEqual(roster))
        {
            SettledNeighbors = roster.Select(profile => new DailyTodoNeighborRow(profile,
                (talk, gift) => _owner.ChangeInteraction(this, profile.Slug, talk, gift))).ToArray();
            OnPropertyChanged(nameof(SettledNeighbors));
            OnPropertyChanged(nameof(HasSettledNeighbors));
        }
        foreach (var neighbor in SettledNeighbors)
            neighbor.Apply(day?.NeighborInteractions?.GetValueOrDefault(neighbor.Profile.Slug));
        OnPropertyChanged(nameof(Notes));
        OnPropertyChanged(nameof(ExtensionBadge));
    }
}

public sealed class DailyTodoNeighborRow(SettledNeighborInfo profile, Action<bool?, bool?> change) : ObservableObject
{
    private DailyTodoNeighborProgress? _progress;
    public SettledNeighborInfo Profile => profile;
    public bool Talked
    {
        get => _progress?.Talked == true;
        set { if (value != Talked) change(value, null); }
    }
    public bool Gifted
    {
        get => _progress?.Gifted == true;
        set { if (value != Gifted) change(null, value); }
    }

    internal void Apply(DailyTodoNeighborProgress? progress)
    {
        _progress = progress;
        OnPropertyChanged(nameof(Talked));
        OnPropertyChanged(nameof(Gifted));
    }
}
