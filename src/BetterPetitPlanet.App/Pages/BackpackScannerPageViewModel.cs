using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Automation.Modules.Backpack;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Integrations.Gameta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.App.Pages;

public sealed record BackpackTotalRow(string Name, string TabName, string RatingText, string CountText, int Slots);
public sealed record BackpackPendingRow(string TabName, string PositionText, string QuantityText, string TopCandidateText, string ReasonText);

public partial class BackpackScannerPageViewModel : ObservableObject
{
    private readonly BackpackScanService _scanner;
    private readonly UILocalization _text;
    private readonly AppPathResolver _paths;
    private readonly AppLifetime _lifetime;
    private readonly WikiUnlockStore _unlocks;
    private readonly LiveOverlayCoordinator? _overlay;
    private CancellationTokenSource? _cts;
    private BackpackResult? _lastResult;
    private BackpackAssetSummary? _assets;

    public IReadOnlyList<LocalizedChoice<BackpackScanMode>> ScanModeOptions { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModeHintText))]
    private BackpackScanMode _selectedScanMode = BackpackScanMode.CaptureAndClickUncertain;
    [ObservableProperty] private bool _useGameAssetSeeds = true;

    [ObservableProperty] private bool _tabMaterials = true;
    [ObservableProperty] private bool _tabConsumables = true;
    [ObservableProperty] private bool _tabFurniture = true;
    [ObservableProperty] private bool _tabCreatures = true;
    [ObservableProperty] private bool _tabClothing = true;
    [ObservableProperty] private bool _tabTools = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyPropertyChangedFor(nameof(CanResolveUncertain))]
    [NotifyPropertyChangedFor(nameof(CanUseResult))]
    private bool _isRunning;

    [ObservableProperty] private string _stageText = string.Empty;
    [ObservableProperty] private string _detailText = string.Empty;
    [ObservableProperty] private string _assetStatusText = string.Empty;
    [ObservableProperty] private string _slotStatsText = "0 / 0";
    [ObservableProperty] private string _coinsText = "--";
    [ObservableProperty] private string _fastPathRateText = "--";
    [ObservableProperty] private string _elapsedText = "0.0 s";
    [ObservableProperty] private IReadOnlyList<BackpackSlotVisual>? _pageSlots;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiagnosticsDirectory))]
    private string? _diagnosticsDirectory;

    public ObservableCollection<BackpackTotalRow> Totals { get; } = [];
    public ObservableCollection<BackpackPendingRow> PendingItems { get; } = [];

    public bool CanStart => !IsRunning;
    public bool CanStop => IsRunning;
    public bool CanResolveUncertain => !IsRunning && _lastResult is { UnknownCount: > 0 };
    public bool HasDiagnosticsDirectory => !string.IsNullOrEmpty(DiagnosticsDirectory) && Directory.Exists(DiagnosticsDirectory);
    public bool CanUseResult => !IsRunning && _lastResult is not null;
    public string ModeHintText => T(SelectedScanMode switch
    {
        BackpackScanMode.CaptureFirstOffline => "OfflineHint",
        BackpackScanMode.ClickOcrOnly => "ClickHint",
        _ => "HybridHint"
    });

    public BackpackScannerPageViewModel(BackpackScanService scanner, UILocalization text, AppPathResolver paths,
        AppLifetime lifetime, WikiUnlockStore unlocks, LiveOverlayCoordinator? overlay = null)
    {
        _scanner = scanner;
        _text = text;
        _paths = paths;
        _lifetime = lifetime;
        _unlocks = unlocks;
        _overlay = overlay;
        ScanModeOptions = text.Choices(new[] { BackpackScanMode.CaptureFirstOffline,
            BackpackScanMode.CaptureAndClickUncertain, BackpackScanMode.ClickOcrOnly }, "UI.Backpack.Mode.");
        text.Changed += (_, _) => RefreshLabels();
        RefreshLabels();
        _ = RefreshAssetsCommand.ExecuteAsync(null);
    }

    private string T(string key, params (string Name, object? Value)[] values) => _text.Get("UI.Backpack." + key, values);

    private void RefreshLabels()
    {
        OnPropertyChanged(nameof(ModeHintText));
        ShowAssets();
        if (IsRunning) return;
        if (_lastResult is { } result) ApplyResult(result);
        else
        {
            StageText = T("Ready");
            DetailText = T("Hint");
        }
    }

    private void ShowAssets() => AssetStatusText = _assets switch
    {
        null => T("Stage.Loading"),
        { } data => T("Assets", ("templates", data.DatasetTemplates),
            ("catalog", data.CatalogItems), ("learned", data.RuntimePrototypes))
    };

    [RelayCommand]
    private async Task RefreshAssetsAsync()
    {
        try
        {
            _assets = await Task.Run(() => BackpackScanner.InspectAssets(_paths), _lifetime.Token);
            ShowAssets();
        }
        catch (OperationCanceledException) when (_lifetime.Token.IsCancellationRequested) { }
        catch (Exception ex) { AssetStatusText = ex.Message; }
    }

    [RelayCommand]
    private Task StartScanAsync() => _lifetime.TrackAsync(RunAsync(null));

    [RelayCommand]
    private Task ResolveUncertainAsync() => CanResolveUncertain ? _lifetime.TrackAsync(RunAsync(_lastResult)) : Task.CompletedTask;

    [RelayCommand]
    private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private void OpenDiagnostics()
    {
        if (!HasDiagnosticsDirectory) return;
        try { Process.Start(new ProcessStartInfo(DiagnosticsDirectory!) { UseShellExecute = true }); }
        catch (Exception ex) { DetailText = ex.Message; }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (_lastResult is not { } result || IsRunning) return;
        try
        {
            string directory = string.IsNullOrEmpty(result.DiagnosticsDirectory)
                ? _paths.DataPath($"backpack_scanner/exports/{Guid.NewGuid():N}") : result.DiagnosticsDirectory;
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, "inventory.json");
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { result.Coins, result.Totals, result.Slots },
                new JsonSerializerOptions { WriteIndented = true }), _lifetime.Token);
            DetailText = T("Saved", ("path", file));
        }
        catch (Exception ex) { DetailText = ex.Message; }
    }

    [RelayCommand]
    private void Sync()
    {
        if (_lastResult is not { } result || IsRunning) return;
        try
        {
            int count = _unlocks.SetItemsCollected(result.Totals.Select(t => t.Item.Name), true);
            DetailText = T("Synced", ("count", count));
        }
        catch (Exception ex) { DetailText = ex.Message; }
    }

    private async Task RunAsync(BackpackResult? previous)
    {
        if (IsRunning) return;
        var tabs = previous?.PendingSlots.Select(s => s.Key.TabId).Distinct().ToArray() ?? GetSelectedTabs();
        if (tabs.Length == 0) { DetailText = T("Select"); return; }
        var options = new BackpackScanOptions
        {
            Tabs = tabs, ScanMode = SelectedScanMode, UseGameAssetSeeds = UseGameAssetSeeds
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _cts = cts;
        IsRunning = true;
        PageSlots = null;
        _overlay?.BeginBackpackScan();
        StageText = T("Waiting");
        DetailText = T("Focus");
        var sw = Stopwatch.StartNew();
        var progress = new Progress<BackpackScanProgress>(p =>
        {
            if (_cts != cts) return;
            StageText = T("Stage." + p.Stage);
            DetailText = p.Stage == BackpackStage.Offline ? T("Free")
                : p.CurrentTab is { } tab ? p.PagesCaptured > 0
                    ? T("Page", ("tab", T("Tab." + tab)), ("page", p.PagesCaptured)) : T("Tab." + tab)
                : StageText;
            ElapsedText = $"{sw.Elapsed.TotalSeconds:F1} s";
            SlotStatsText = $"{p.IdentifiedSlots} / {p.UnknownSlots}";
            if (p.PageSlots is not null) PageSlots = p.PageSlots;
            _overlay?.UpdateBackpackProgress(p);
        });
        try
        {
            var result = await Task.Run(() => _scanner.RunAsync(options, previous, progress, cts.Token), cts.Token);
            ApplyResult(result);
            await RefreshAssetsAsync();
        }
        catch (OperationCanceledException)
        {
            StageText = T("Stage.Cancelled");
            DetailText = T("Hint");
        }
        catch (Exception ex)
        {
            StageText = T("Failed");
            DetailText = ex.Message is "BackpackBusy" or "BackpackFocus" or "BackpackInput" or
                "BackpackCapture" or "BackpackOCRUnavailable" or "BackpackScene" ? T(ex.Message) : ex.Message;
        }
        finally
        {
            _overlay?.EndBackpackScan();
            ElapsedText = $"{sw.Elapsed.TotalSeconds:F1} s";
            _cts = null;
            IsRunning = false;
        }
    }

    private void ApplyResult(BackpackResult result)
    {
        _lastResult = result;
        DiagnosticsDirectory = result.DiagnosticsDirectory;
        CoinsText = result.Coins.HasValue ? $"{result.Coins.Value:N0}" : "--";
        SlotStatsText = $"{result.IdentifiedCount} / {result.UnknownCount}";
        FastPathRateText = result.Slots.Count > 0 ? $"{result.FastPathRate:P1}" : "--";
        StageText = T("Stage.Completed");
        DetailText = T("Summary", ("items", result.Totals.Length), ("known", result.IdentifiedCount),
            ("unknown", result.UnknownCount));
        Totals.Clear();
        foreach (var total in result.Totals.OrderBy(t => t.Item.Tab).ThenByDescending(t => t.Count))
        {
            string rating = total.Item.Rating switch
            {
                StarRating.None => "-", StarRating.ThreeShiny => "3+", var other => ((int)other).ToString()
            };
            string count = total.LowerBound ? $"≥{total.Count}" : total.Count.ToString();
            Totals.Add(new(total.Item.Name, T("Tab." + total.Item.Tab), rating, count, total.Slots));
        }
        PendingItems.Clear();
        foreach (var slot in result.PendingSlots)
        {
            string pos = $"{slot.Key.LogicalRow + 1} × {slot.Key.Col + 1}";
            string qty = slot.Quantity.Count?.ToString() ?? "?";
            string cand = slot.Match.Top1 is { } best ? $"{best.Item.Name} ({best.Score:F2})" : "-";
            string reason = slot.DetailTimedOut ? "Timeout" : slot.Match.Hardened ? "Conflict"
                : slot.Clicked ? "Mismatch" : "Low";
            PendingItems.Add(new(T("Tab." + slot.Key.TabId), pos, qty, cand, T(reason)));
        }
    }

    private BackpackTab[] GetSelectedTabs()
    {
        var list = new List<BackpackTab>(6);
        if (TabConsumables) list.Add(BackpackTab.Consumables);
        if (TabMaterials) list.Add(BackpackTab.Planting);
        if (TabCreatures) list.Add(BackpackTab.Creatures);
        if (TabClothing) list.Add(BackpackTab.Clothes);
        if (TabFurniture) list.Add(BackpackTab.Furniture);
        if (TabTools) list.Add(BackpackTab.Other);
        return list.ToArray();
    }
}
