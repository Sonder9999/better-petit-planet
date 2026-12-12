using System;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.DailyTodo;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class DailyTodoTest : IDisposable
{
    private readonly string _tempRoot;

    public DailyTodoTest()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"bpp_daily_todo_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp directory cleanup failures
        }
    }

    [Fact]
    public void LoadTemplate_FirstRun_InitializesDefaultTemplateAndPersistsConfig()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 9, 30, 0, TimeSpan.FromHours(8)));
        var store = new DailyTodoStore(_tempRoot, clock);

        var template = store.LoadTemplate();

        Assert.Equal(DailyTodoTemplateDocument.CurrentSchemaVersion, template.SchemaVersion);
        Assert.Equal(10, template.Items.Count);
        Assert.True(File.Exists(store.TemplateFilePath));
        Assert.EndsWith(Path.Combine("config", "daily_todo_template.json"), store.TemplateFilePath);
        Assert.Contains(template.Items, item => item.Id == "neighbor-talk-gift" && item.ExtensionKind == "NeighborInteraction");
    }

    [Fact]
    public void SaveTemplate_NormalizesBlankTitlesDuplicateIdsAndDefaultCategory()
    {
        var store = new DailyTodoStore(_tempRoot);
        var doc = new DailyTodoTemplateDocument
        {
            Items =
            [
                new DailyTodoTemplateItem { Id = "  dup-id ", Title = "  测试待办 A  ", Category = "  ", Notes = "  备注1  " },
                new DailyTodoTemplateItem { Id = "dup-id", Title = "测试待办 B", Category = "自定义", Notes = "" },
                new DailyTodoTemplateItem { Id = "empty-title", Title = "   ", Category = "自定义" }
            ]
        };

        store.SaveTemplate(doc);
        var loaded = store.LoadTemplate();

        Assert.Equal(2, loaded.Items.Count);
        Assert.Equal("dup-id", loaded.Items[0].Id);
        Assert.Equal("测试待办 A", loaded.Items[0].Title);
        Assert.Equal(DailyTodoTemplateItem.DefaultCategory, loaded.Items[0].Category);
        Assert.Equal("备注1", loaded.Items[0].Notes);
        Assert.NotEqual(loaded.Items[0].Id, loaded.Items[1].Id);
    }

    [Fact]
    public void SetItemCompleted_RecordsTimestampAndAppendsCheckUncheckEvents()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 10, 15, 30, TimeSpan.FromHours(8)));
        var store = new DailyTodoStore(_tempRoot, clock);
        var template = store.LoadTemplate();
        var target = template.Items[0];

        var afterCheck = store.SetItemCompleted("2026-12-12", target, completed: true);
        Assert.True(File.Exists(store.HistoryFilePath));
        Assert.EndsWith(Path.Combine("data", "state", "daily_todo_history.json"), store.HistoryFilePath);
        Assert.Single(afterCheck.Days["2026-12-12"].Completions);
        Assert.Equal(clock.GetLocalNow(), afterCheck.Days["2026-12-12"].Completions[0].CompletedAt);
        Assert.Single(afterCheck.Events);
        Assert.Equal("completed", afterCheck.Events[0].Action);

        clock.Advance(TimeSpan.FromMinutes(5));
        var afterUncheck = store.SetItemCompleted("2026-12-12", target, completed: false);
        Assert.Empty(afterUncheck.Days["2026-12-12"].Completions);
        Assert.Equal(2, afterUncheck.Events.Count);
        Assert.Equal("unchecked", afterUncheck.Events[1].Action);
        Assert.Equal(clock.GetLocalNow(), afterUncheck.Events[1].Timestamp);
    }

    [Fact]
    public void DailyReset_AdvancesToNextDay_ClearsTodayChecksWhilePreservingHistory()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 23, 50, 0, TimeSpan.FromHours(8)));
        var store = new DailyTodoStore(_tempRoot, clock);
        var vm = new DailyRoutinePageViewModel(store);

        vm.Items[0].IsCompleted = true;
        vm.Items[1].IsCompleted = true;
        Assert.Equal("已完成 2 / 10", vm.ProgressSummary);
        Assert.True(vm.HasRecentHistory);

        // Advance clock past midnight to next local day
        clock.Advance(TimeSpan.FromMinutes(20));
        vm.OnNavigatedTo();

        Assert.All(vm.Items, row => Assert.False(row.IsCompleted));
        Assert.Equal("已完成 0 / 10", vm.ProgressSummary);
        Assert.Equal(0, vm.ProgressPercent);
        Assert.True(vm.HasRecentHistory);
        Assert.Contains(vm.RecentDays, day => day.Date == "2026-12-12" && day.CountText == "2 项完成");
    }

    [Fact]
    public void ViewModel_AddEditAndRemoveCustomItem_PersistsTemplateChanges()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.FromHours(8)));
        var store = new DailyTodoStore(_tempRoot, clock);
        var vm = new DailyRoutinePageViewModel(store);

        // Add
        vm.NewItemTitle = "收集星海特产";
        vm.NewItemCategory = "探索日常";
        vm.NewItemNotes = "优先去云海星屿";
        vm.AddOrSaveItemCommand.Execute(null);

        var added = vm.Items.Last();
        Assert.Equal("收集星海特产", added.Title);
        Assert.Equal("探索日常", added.Category);
        Assert.Equal("优先去云海星屿", added.Notes);

        // Edit
        vm.BeginEditItemCommand.Execute(added);
        Assert.True(vm.IsEditing);
        vm.NewItemTitle = "收集星海特产与贝壳";
        vm.NewItemCategory = "种植与采集";
        vm.NewItemNotes = "含海滩赶海";
        vm.AddOrSaveItemCommand.Execute(null);

        Assert.False(vm.IsEditing);
        var reloaded = store.LoadTemplate();
        var editedItem = Assert.Single(reloaded.Items, item => item.Id == added.Id);
        Assert.Equal("收集星海特产与贝壳", editedItem.Title);
        Assert.Equal("种植与采集", editedItem.Category);
        Assert.Equal("含海滩赶海", editedItem.Notes);

        // Remove
        var rowToRemove = vm.Items.Single(r => r.Id == added.Id);
        vm.RemoveItemCommand.Execute(rowToRemove);
        Assert.DoesNotContain(vm.Items, r => r.Id == added.Id);
        Assert.DoesNotContain(store.LoadTemplate().Items, item => item.Id == added.Id);
    }

    [Fact]
    public void ViewModel_MoveUpAndMoveDown_ReordersItemsAndPersistsOrder()
    {
        var store = new DailyTodoStore(_tempRoot);
        var vm = new DailyRoutinePageViewModel(store);

        string firstId = vm.Items[0].Id;
        string secondId = vm.Items[1].Id;

        Assert.False(vm.Items[0].CanMoveUp);
        Assert.True(vm.Items[0].CanMoveDown);

        vm.MoveDownCommand.Execute(vm.Items[0]);
        Assert.Equal(secondId, vm.Items[0].Id);
        Assert.Equal(firstId, vm.Items[1].Id);

        var persisted = store.LoadTemplate();
        Assert.Equal(secondId, persisted.Items[0].Id);
        Assert.Equal(firstId, persisted.Items[1].Id);

        vm.MoveUpCommand.Execute(vm.Items[1]);
        Assert.Equal(firstId, vm.Items[0].Id);
        Assert.Equal(secondId, vm.Items[1].Id);
    }

    [Fact]
    public void ResetDefaultTemplate_RestoresTenDefaultsWithoutClearingHistory()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.FromHours(8)));
        var store = new DailyTodoStore(_tempRoot, clock);
        var vm = new DailyRoutinePageViewModel(store);

        vm.Items[0].IsCompleted = true;
        vm.RemoveItemCommand.Execute(vm.Items[0]);
        Assert.Equal(9, vm.Items.Count);

        vm.ResetDefaultTemplateCommand.Execute(null);

        Assert.Equal(10, vm.Items.Count);
        Assert.True(vm.Items[0].IsCompleted);
        var history = store.LoadHistory();
        Assert.Single(history.Days["2026-12-12"].Completions);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private DateTimeOffset _current;

        public FixedTimeProvider(DateTimeOffset initial)
        {
            _current = initial;
        }

        public override TimeZoneInfo LocalTimeZone =>
            TimeZoneInfo.CreateCustomTimeZone("TestUTC8", _current.Offset, "TestUTC8", "TestUTC8");

        public override DateTimeOffset GetUtcNow() => _current.ToUniversalTime();

        public void Advance(TimeSpan delta) => _current = _current.Add(delta);
    }
}
