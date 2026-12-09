using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Woodcutting;

public enum WoodcuttingMode
{
    PreviewOnly = 0,
    ChopAndShake = 1,
    ChopOnly = 2,
    ShakeOnly = 3
}

public enum WoodcuttingStage
{
    Idle = 0,
    Previewing = 1,
    Navigating = 2,
    Aligning = 3,
    Shaking = 4,
    Chopping = 5,
    PickingUp = 6,
    Eating = 7,
    RecoveringStuck = 8,
    Completed = 9,
    Stopped = 10
}

public enum WoodcuttingToastKind
{
    None = 0,
    LowStamina = 1,
    BagFull = 2,
    TreeExhausted = 3,
    UnknownBanner = 4
}

public sealed record TreeVisualTarget(
    string ClassKey,
    float Confidence,
    double CxNorm,
    double CyNorm,
    double WidthNorm,
    double HeightNorm,
    double BaseYNorm,
    double CenterErrorNorm);

public sealed record ShakeLockBadgeResult(
    bool IsLocked,
    double BrightRatio,
    double CompactnessScore);

public sealed record ChopHitFeedbackResult(
    bool HitConfirmed,
    double MotionEnergy,
    double FlashRatio);

public sealed record WoodcuttingRunStats(
    WoodcuttingStage Stage,
    string StageLabel,
    int VisibleChoppableCount,
    int CompletedTreeCount,
    int TotalTargetCount,
    int ShakeCount,
    int ChopSwingCount,
    int AutoEatCount,
    int StuckRecoveryCount,
    string CurrentTargetId);

public sealed class WoodcuttingOptions
{
    public WoodcuttingMode Mode { get; set; } = WoodcuttingMode.PreviewOnly;
    public bool ShakeBeforeChop { get; set; } = true;
    public bool EnablePickupSweep { get; set; } = true;
    public bool AutoEatEnabled { get; set; } = true;
    public int AutoEatDelayMs { get; set; } = 3000;
    public int MaxChopSwingsPerTree { get; set; } = 4;
    public double AlignCenterToleranceNorm { get; set; } = 0.065;
    public double ApproachBaseYNorm { get; set; } = 0.62;
    public int MaxStuckRecoveriesPerSegment { get; set; } = 3;
}

/// <summary>
/// Persists daily completed tree POI IDs with a 06:00 local-time reset boundary
/// (matching Petit Planet's daily resource refresh cycle).
/// </summary>
public sealed class DailyWoodcuttingProgressStore
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private ProgressDocument _doc = new();

    public DailyWoodcuttingProgressStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(AppContext.BaseDirectory, "User", "woodcutting_progress.json")
            : filePath;
        LoadUnsafe();
    }

    public static string ComputeCycleKey(DateTimeOffset localNow)
    {
        var effectiveDate = localNow.Hour < 6
            ? localNow.Date.AddDays(-1)
            : localNow.Date;
        return effectiveDate.ToString("yyyy-MM-dd");
    }

    public HashSet<string> GetCompletedIds(string mapKey, DateTimeOffset? now = null)
    {
        string cycle = ComputeCycleKey(now ?? DateTimeOffset.Now);
        lock (_lock)
        {
            EnsureCycleUnsafe(cycle);
            if (_doc.CompletedByMap.TryGetValue(mapKey, out var list))
                return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void MarkCompleted(string mapKey, string poiId, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(mapKey) || string.IsNullOrWhiteSpace(poiId))
            return;

        string cycle = ComputeCycleKey(now ?? DateTimeOffset.Now);
        lock (_lock)
        {
            EnsureCycleUnsafe(cycle);
            if (!_doc.CompletedByMap.TryGetValue(mapKey, out var list))
            {
                list = [];
                _doc.CompletedByMap[mapKey] = list;
            }
            if (!list.Exists(x => string.Equals(x, poiId, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(poiId);
                SaveUnsafe();
            }
        }
    }

    public void ResetMap(string mapKey, DateTimeOffset? now = null)
    {
        string cycle = ComputeCycleKey(now ?? DateTimeOffset.Now);
        lock (_lock)
        {
            EnsureCycleUnsafe(cycle);
            _doc.CompletedByMap.Remove(mapKey);
            SaveUnsafe();
        }
    }

    public void ResetAll(DateTimeOffset? now = null)
    {
        string cycle = ComputeCycleKey(now ?? DateTimeOffset.Now);
        lock (_lock)
        {
            _doc = new ProgressDocument { CycleKey = cycle };
            SaveUnsafe();
        }
    }

    private void EnsureCycleUnsafe(string cycleKey)
    {
        if (!string.Equals(_doc.CycleKey, cycleKey, StringComparison.Ordinal))
        {
            _doc = new ProgressDocument { CycleKey = cycleKey };
            SaveUnsafe();
        }
    }

    private void LoadUnsafe()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;
            string json = File.ReadAllText(_filePath);
            var parsed = JsonSerializer.Deserialize<ProgressDocument>(json);
            if (parsed is not null)
                _doc = parsed;
        }
        catch
        {
            _doc = new ProgressDocument();
        }
    }

    private void SaveUnsafe()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_doc, new JsonSerializerOptions { WriteIndented = true });
            string tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            // best effort persistence
        }
    }

    private sealed class ProgressDocument
    {
        public string CycleKey { get; set; } = string.Empty;
        public Dictionary<string, List<string>> CompletedByMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
