using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public enum StaminaGuardResult
{
    Ready,
    WaitingTriggerDelay,
    Replenished,
    OutOfFoodAbort,
    StillDepleted,
    CooldownActive,
    CaptureUnavailable
}

/// <summary>
/// Stamina &amp; food guard controller (ported from lab SDD #04, jitter-tolerant delay absorbed from PR #18).
/// When Z-key stamina hits red "0", observes for the configured delay (default 3s, tolerating 800ms single-frame drops)
/// before pressing Z once and enforcing a 10-second cooldown so eating animations / movement never trigger repeated Z presses.
/// </summary>
public sealed class StaminaGuardController
{
    public const long DefaultEatCooldownMs = 10_000;
    public const long DefaultTriggerDelayMs = 3_000;

    /// <summary>归零状态连续可见的中断容忍时长；超过该间隔视为新的一次触发，重新计时。</summary>
    private const long ZeroDetectionGapResetMs = 800;

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;
    private readonly long _eatCooldownMs;
    private readonly long _defaultTriggerDelayMs;
    private readonly Func<long>? _triggerDelayMsProvider;
    private long _lastEatAttemptTickMs = long.MinValue;
    private long _zeroFirstSeenTickMs = long.MinValue;
    private long _lastZeroSeenTickMs = long.MinValue;

    public StaminaGuardController(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        ILogger logger,
        long eatCooldownMs = DefaultEatCooldownMs,
        long triggerDelayMs = DefaultTriggerDelayMs,
        Func<long>? triggerDelayMsProvider = null)
    {
        _processDetector = processDetector;
        _inputOwner = inputOwner;
        _logger = logger;
        _eatCooldownMs = Math.Max(1000, eatCooldownMs);
        _defaultTriggerDelayMs = Math.Clamp(triggerDelayMs, 0, 30_000);
        _triggerDelayMsProvider = triggerDelayMsProvider;
    }

    public void ResetCooldown()
    {
        _lastEatAttemptTickMs = long.MinValue;
        ClearZeroTracking();
    }

    /// <summary>距离按下 Z 还剩多少毫秒；未处于等待状态或已恢复超时时返回 0。</summary>
    public long PendingEatRemainingMs
    {
        get
        {
            long firstSeen = Volatile.Read(ref _zeroFirstSeenTickMs);
            long lastSeen = Volatile.Read(ref _lastZeroSeenTickMs);
            if (firstSeen == long.MinValue || lastSeen == long.MinValue)
                return 0;

            long now = Environment.TickCount64;
            if (now - lastSeen > ZeroDetectionGapResetMs)
                return 0;

            long triggerDelayMs = Math.Clamp(_triggerDelayMsProvider?.Invoke() ?? _defaultTriggerDelayMs, 0, 30_000);
            long waited = now - firstSeen;
            return waited >= triggerDelayMs ? 0 : triggerDelayMs - waited;
        }
    }

    public StaminaGuardResult EnsureStamina(IntPtr hwnd, StaminaWarningResult currentObservation, CancellationToken ct)
    {
        long now = Environment.TickCount64;

        if (currentObservation.IsNoFoodToast)
        {
            ClearZeroTracking();
            if (_lastEatAttemptTickMs == long.MinValue || now - _lastEatAttemptTickMs >= _eatCooldownMs)
            {
                _lastEatAttemptTickMs = now;
                _logger.LogWarning("[StaminaGuard] 检测到顶部无食物提示 (score={Score:P0})，中止补食", currentObservation.NoFoodMatchScore);
            }
            return StaminaGuardResult.OutOfFoodAbort;
        }

        if (!currentObservation.IsPouchEmptyIcon)
        {
            long lastSeen = Volatile.Read(ref _lastZeroSeenTickMs);
            if (lastSeen != long.MinValue && now - lastSeen > ZeroDetectionGapResetMs)
            {
                ClearZeroTracking();
            }
            return StaminaGuardResult.Ready;
        }

        if (_lastEatAttemptTickMs != long.MinValue && now - _lastEatAttemptTickMs < _eatCooldownMs)
        {
            ClearZeroTracking();
            return StaminaGuardResult.CooldownActive;
        }

        long triggerDelayMs = Math.Clamp(_triggerDelayMsProvider?.Invoke() ?? _defaultTriggerDelayMs, 0, 30_000);
        if (triggerDelayMs > 0)
        {
            // 单帧抖动丢检不算中断：只有归零状态连续消失超过容忍时长，才重新计时
            long prevLastSeen = Volatile.Read(ref _lastZeroSeenTickMs);
            bool started = prevLastSeen == long.MinValue || now - prevLastSeen > ZeroDetectionGapResetMs;
            if (started)
                Volatile.Write(ref _zeroFirstSeenTickMs, now);
            Volatile.Write(ref _lastZeroSeenTickMs, now);

            long firstSeen = Volatile.Read(ref _zeroFirstSeenTickMs);
            if (firstSeen == long.MinValue)
            {
                firstSeen = now;
                Volatile.Write(ref _zeroFirstSeenTickMs, now);
            }

            long waitedMs = now - firstSeen;
            if (waitedMs < triggerDelayMs)
            {
                if (started)
                {
                    _logger.LogInformation("[StaminaGuard] 检测到力气归零 (redZero={Px}px)，等待 {DelaySec:0.0}s 后按 Z 补食（期间恢复则取消）",
                        currentObservation.RedZeroPixels1080p, triggerDelayMs / 1000.0);
                }
                return StaminaGuardResult.WaitingTriggerDelay;
            }
        }

        ClearZeroTracking();
        _lastEatAttemptTickMs = now;
        _logger.LogInformation("[StaminaGuard] 检测到力气归零 (redZero={Px}px, delay={DelayMs}ms)，按一次 Z 键进食并进入 {CooldownSec}s 冷却",
            currentObservation.RedZeroPixels1080p, triggerDelayMs, _eatCooldownMs / 1000);

        if (!AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, "Z", holdMs: 50))
        {
            _logger.LogWarning("[StaminaGuard] 游戏不在前台，取消按 Z 补食");
            return StaminaGuardResult.StillDepleted;
        }

        // Brief settle check for immediate "no food" toast; do NOT re-press Z during the 10s cooldown.
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < 450)
        {
            Thread.Sleep(150);
            using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is null || frame.Empty())
                return StaminaGuardResult.CaptureUnavailable;

            var obs = StaminaWarningDetector.Detect(frame);
            if (obs.IsNoFoodToast)
            {
                _logger.LogWarning("[StaminaGuard] 按 Z 后出现无食物提示 (score={Score:P0})，判定无粮中止", obs.NoFoodMatchScore);
                return StaminaGuardResult.OutOfFoodAbort;
            }
            if (!obs.IsPouchEmptyIcon)
            {
                _logger.LogInformation("[StaminaGuard] 补食成功，力气已恢复 (耗时 {Ms}ms)", sw.ElapsedMilliseconds);
                return StaminaGuardResult.Replenished;
            }
        }

        _logger.LogInformation("[StaminaGuard] 已发送一次 Z 键，等待进食动画与体力恢复（{CooldownSec}s 内不再重复按 Z）", _eatCooldownMs / 1000);
        return StaminaGuardResult.StillDepleted;
    }

    private void ClearZeroTracking()
    {
        Volatile.Write(ref _zeroFirstSeenTickMs, long.MinValue);
        Volatile.Write(ref _lastZeroSeenTickMs, long.MinValue);
    }
}

/// <summary>
/// Dialogue & new-species settlement popup skipper (ported from lab SDD #05).
/// </summary>
public sealed class DialogSkipController
{
    private readonly GameProcessDetector _processDetector;
    private readonly ILogger _logger;

    public DialogSkipController(GameProcessDetector processDetector, ILogger logger)
    {
        _processDetector = processDetector;
        _logger = logger;
    }

    public bool SkipUntilWorldPlayable(IntPtr hwnd, CommonPerceptionPipeline pipeline, CancellationToken ct, int maxClicks = 12)
    {
        for (int click = 0; click < maxClicks && !ct.IsCancellationRequested; click++)
        {
            if (AutomationFrameHelper.IsF12Pressed() || !_processDetector.IsGameForeground())
                return false;

            using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is null || frame.Empty())
                return false;

            var wheel = pipeline.WheelDetector.Detect(frame, matchSlots: false);
            var scene = SceneStateDetector.Detect(frame, wheel);
            if (scene.State == GameSceneState.WorldPlayable)
            {
                if (click > 0)
                    _logger.LogInformation("[DialogSkip] 新品种/对话弹窗已跳过 (共点击 {Clicks} 次)", click);
                return true;
            }
            if (scene.State != GameSceneState.DialogueOrNewSpecies)
                return false;

            _logger.LogDebug("[DialogSkip] 检测到对话/新品种弹窗 (ratio={Ratio:P0})，点击左键跳过 #{Click}", scene.DialogueBoxRatio, click + 1);
            AutomationInputHelper.TryLeftClick(_processDetector, holdMs: 35);
            Thread.Sleep(200);
        }

        return false;
    }
}

/// <summary>
/// Dynamic 9-slot Tab tool-wheel switcher (ported from lab SDD #02 using sunlit-snow hardened ToolWheelDetector).
/// </summary>
public sealed class ToolWheelSwitcher
{
    private const int PollMs = 45;
    private const int TimeoutMs = 560;
    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;

    public ToolWheelSwitcher(GameProcessDetector processDetector, InputOwner inputOwner, ILogger logger)
    {
        _processDetector = processDetector;
        _inputOwner = inputOwner;
        _logger = logger;
    }

    public bool SwitchTo(IntPtr hwnd, CommonPerceptionPipeline pipeline, FishingToolType target, CancellationToken ct)
    {
        if (target is FishingToolType.Unknown or FishingToolType.Empty)
            return false;

        using (Mat? preFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
        {
            if (preFrame is null || preFrame.Empty())
                return false;
            if (pipeline.ToolDetector.Detect(preFrame).Tool == target)
                return true;
            if (pipeline.WheelDetector.Detect(preFrame, matchSlots: false).IsOpen)
                return false;
        }

        _logger.LogInformation("[ToolWheel] 开始通过 Tab 轮盘动态切换工具 -> {Target}", target);
        bool aimed = false;
        bool sawWheel = false;
        ClientWindowRect lastRect = default;

        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "Tab"))
            return false;

        try
        {
            var sw = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < TimeoutMs)
            {
                if (AutomationFrameHelper.IsF12Pressed() || !_processDetector.IsGameForeground())
                    break;

                Thread.Sleep(PollMs);
                using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out var rect);
                if (frame is null || frame.Empty())
                    continue;
                lastRect = rect;

                var wheel = pipeline.WheelDetector.Detect(frame, matchSlots: true);
                if (!wheel.IsOpen)
                    continue;

                sawWheel = true;
                var match = wheel.SafeSlots
                    .Where(s => s.Tool == target)
                    .OrderByDescending(s => s.Confidence)
                    .FirstOrDefault();

                if (match is null)
                    continue;

                double nx = match.NormCenter?.X ?? (match.Center.X / (double)frame.Width);
                double ny = match.NormCenter?.Y ?? (match.Center.Y / (double)frame.Height);
                _logger.LogInformation("[ToolWheel] 命中槽位 #{Slot} ({Tool}, conf={Conf:P0})，移动光标至 ({Nx:F3}, {Ny:F3})",
                    match.SlotIndex, match.Tool, match.Confidence, nx, ny);
                AutomationFrameHelper.SetCursorNormalized(rect, nx, ny);
                Thread.Sleep(55);
                aimed = true;
                break;
            }

            if (!aimed && sawWheel && lastRect.Width > 0)
            {
                _logger.LogWarning("[ToolWheel] 未在轮盘中匹配到目标工具 {Target}，移回中心取消选择", target);
                AutomationFrameHelper.SetCursorNormalized(lastRect, 0.5, 0.5);
                Thread.Sleep(35);
            }
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, "Tab");
        }

        if (!aimed)
            return false;

        var verifySw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && verifySw.ElapsedMilliseconds < TimeoutMs)
        {
            Thread.Sleep(PollMs);
            using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is null || frame.Empty())
                continue;
            if (!pipeline.WheelDetector.Detect(frame, matchSlots: false).IsOpen &&
                pipeline.ToolDetector.Detect(frame).Tool == target)
            {
                _logger.LogInformation("[ToolWheel] 工具切换验证通过: {Target} (耗时 {Ms}ms)", target, verifySw.ElapsedMilliseconds);
                return true;
            }
        }

        _logger.LogWarning("[ToolWheel] 释放 Tab 后未能确认切换至 {Target}", target);
        return false;
    }
}

#region Resident Assist Externalized Rules & Enhanced Common Controllers

public sealed class ResidentAssistRules
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    [JsonPropertyName("dialogue")]
    public DialogueRuleConfig Dialogue { get; set; } = new();

    [JsonPropertyName("autoPick")]
    public AutoPickRuleConfig AutoPick { get; set; } = new();

    [JsonPropertyName("cooking")]
    public CookingRuleConfig Cooking { get; set; } = new();

    [JsonPropertyName("scheduler")]
    public ResidentSchedulerRuleConfig Scheduler { get; set; } = new();
}

public sealed class DialogueRuleConfig
{
    [JsonPropertyName("neighborMenuBlacklist")]
    public List<string> NeighborMenuBlacklist { get; set; } = [];

    [JsonPropertyName("pauseOnRightOptionCapsule")]
    public bool PauseOnRightOptionCapsule { get; set; } = true;

    [JsonPropertyName("pauseOnBottomWaitingDots")]
    public bool PauseOnBottomWaitingDots { get; set; } = true;
}

public sealed class AutoPickRuleConfig
{
    [JsonPropertyName("normalPickKeywords")]
    public List<string> NormalPickKeywords { get; set; } = [];

    [JsonPropertyName("harvestKeywords")]
    public List<string> HarvestKeywords { get; set; } = [];

    [JsonPropertyName("snowballKeywords")]
    public List<string> SnowballKeywords { get; set; } = [];

    [JsonPropertyName("itemWhitelist")]
    public List<string> ItemWhitelist { get; set; } = [];

    [JsonPropertyName("itemBlacklist")]
    public List<string> ItemBlacklist { get; set; } = [];
}

public sealed class CookingRuleConfig
{
    [JsonPropertyName("highQualityPopupKeywords")]
    public List<string> HighQualityPopupKeywords { get; set; } = [];

    [JsonPropertyName("confirmButtonKeywords")]
    public List<string> ConfirmButtonKeywords { get; set; } = [];

    [JsonPropertyName("cancelButtonKeywords")]
    public List<string> CancelButtonKeywords { get; set; } = [];
}

public sealed class ResidentSchedulerRuleConfig
{
    [JsonPropertyName("foregroundIdleIntervalMs")]
    public int ForegroundIdleIntervalMs { get; set; } = 200;

    [JsonPropertyName("backgroundIdleIntervalMs")]
    public int BackgroundIdleIntervalMs { get; set; } = 500;

    [JsonPropertyName("activeIntervalMs")]
    public int ActiveIntervalMs { get; set; } = 65;

    [JsonPropertyName("activeHoldMs")]
    public int ActiveHoldMs { get; set; } = 1200;
}

/// <summary>
/// Loads Assets/Data/resident_assist_rules.json strictly via AppPathResolver (zero hardcoded paths or wordlists).
/// </summary>
public static class ResidentAssistRulesLoader
{
    public const string RelativeDataDirectory = "Assets/Data";
    public const string RulesFileName = "resident_assist_rules.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string? ResolveRulesPath(string? explicitDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            string direct = Path.Combine(explicitDirectory, RulesFileName);
            if (File.Exists(direct))
                return Path.GetFullPath(direct);
        }

        string? dataDir = AppPathResolver.FindDirectory(
            RelativeDataDirectory,
            explicitPath: explicitDirectory,
            predicate: dir => File.Exists(Path.Combine(dir, RulesFileName)),
            includeProjectSubdir: true);

        return dataDir is null ? null : Path.Combine(dataDir, RulesFileName);
    }

    public static ResidentAssistRules Load(string? explicitFileOrDirectory = null, ILogger? logger = null)
    {
        string? filePath = null;
        if (!string.IsNullOrWhiteSpace(explicitFileOrDirectory) && File.Exists(explicitFileOrDirectory))
        {
            filePath = Path.GetFullPath(explicitFileOrDirectory);
        }
        else
        {
            filePath = ResolveRulesPath(explicitFileOrDirectory);
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            logger?.LogWarning("[ResidentAssistRules] 未找到外部规则文件 {File}，将使用空规则集", RulesFileName);
            return new ResidentAssistRules();
        }

        try
        {
            string json = File.ReadAllText(filePath);
            var parsed = JsonSerializer.Deserialize<ResidentAssistRules>(json, JsonOptions);
            return parsed ?? new ResidentAssistRules();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[ResidentAssistRules] 解析外部规则文件失败: {Path}", filePath);
            return new ResidentAssistRules();
        }
    }
}

public enum DialogueGuardAction
{
    AllowAdvance,
    PauseBlacklistedMenu,
    PauseRightOptionCapsule,
    PauseBottomWaitingDots
}

public readonly record struct DialogueGuardResult(
    DialogueGuardAction Action,
    string MatchedKeyword,
    bool HasRightOptionCapsule,
    bool HasBottomWaitingDots);

/// <summary>
/// Evaluates neighbor dialogue safety guards:
/// - Externalized neighbor first-level menu blacklist
/// - Right-side charcoal option capsules
/// - Bottom 3-dot waiting indicator inside dialogue bubble
/// </summary>
public static class NeighborDialogueGuard
{
    public static readonly FishingNormalizedRect RightOptionCapsuleRoi = new(0.60, 0.42, 0.90, 0.76);
    public static readonly FishingNormalizedRect BottomWaitingDotsRoi = new(0.45, 0.90, 0.55, 0.97);

    public static DialogueGuardResult Evaluate(
        Mat? frame,
        string? recognizedOptionText,
        DialogueRuleConfig? rules = null)
    {
        var cfg = rules ?? ResidentAssistRulesLoader.Load().Dialogue;
        string text = (recognizedOptionText ?? string.Empty).Trim();

        if (!string.IsNullOrWhiteSpace(text) && cfg.NeighborMenuBlacklist.Count > 0)
        {
            string? hit = cfg.NeighborMenuBlacklist.FirstOrDefault(word =>
                !string.IsNullOrWhiteSpace(word) &&
                text.Contains(word.Trim(), StringComparison.OrdinalIgnoreCase));

            if (hit is not null)
            {
                return new DialogueGuardResult(
                    DialogueGuardAction.PauseBlacklistedMenu,
                    hit,
                    HasRightOptionCapsule: true,
                    HasBottomWaitingDots: false);
            }
        }

        bool hasCapsule = cfg.PauseOnRightOptionCapsule && frame is not null && !frame.Empty() && HasRightCharcoalOptionCapsule(frame);
        if (hasCapsule)
        {
            return new DialogueGuardResult(
                DialogueGuardAction.PauseRightOptionCapsule,
                string.Empty,
                HasRightOptionCapsule: true,
                HasBottomWaitingDots: false);
        }

        bool hasDots = cfg.PauseOnBottomWaitingDots && frame is not null && !frame.Empty() && HasBottomThreeWaitingDots(frame);
        if (hasDots)
        {
            return new DialogueGuardResult(
                DialogueGuardAction.PauseBottomWaitingDots,
                string.Empty,
                HasRightOptionCapsule: false,
                HasBottomWaitingDots: true);
        }

        return new DialogueGuardResult(DialogueGuardAction.AllowAdvance, string.Empty, false, false);
    }

    public static bool HasRightCharcoalOptionCapsule(Mat frame)
    {
        using var roi = RightOptionCapsuleRoi.CropView(frame, out _);
        if (roi.Empty() || roi.Width < 40 || roi.Height < 20)
            return false;

        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);
        using var charcoalMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 18), new Scalar(180, 75, 88), charcoalMask);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(7, 5));
        using var closed = new Mat();
        Cv2.MorphologyEx(charcoalMask, closed, MorphTypes.Close, kernel);

        Cv2.FindContours(closed, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double minW = Math.Max(45, frame.Width * 0.08);
        double minH = Math.Max(14, frame.Height * 0.025);
        double maxH = Math.Max(minH + 10, frame.Height * 0.095);

        foreach (var c in contours)
        {
            Rect box = Cv2.BoundingRect(c);
            if (box.Width < minW || box.Height < minH || box.Height > maxH)
                continue;
            double aspect = box.Width / (double)box.Height;
            if (aspect < 2.2)
                continue;
            double fill = Cv2.ContourArea(c) / Math.Max(1.0, box.Width * box.Height);
            if (fill >= 0.58)
                return true;
        }

        return false;
    }

    public static bool HasBottomThreeWaitingDots(Mat frame)
    {
        using var roi = BottomWaitingDotsRoi.CropView(frame, out _);
        if (roi.Empty() || roi.Width < 20 || roi.Height < 10)
            return false;

        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);
        using var dotMask = new Mat();
        // Dark brown/charcoal dots on cream dialogue bubble.
        Cv2.InRange(hsv, new Scalar(0, 0, 15), new Scalar(180, 110, 115), dotMask);

        Cv2.FindContours(dotMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var dotCenters = new List<Point2d>();
        double minArea = Math.Max(6, roi.Width * roi.Height * 0.002);
        double maxArea = Math.Max(minArea + 20, roi.Width * roi.Height * 0.08);

        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < minArea || area > maxArea)
                continue;
            Rect box = Cv2.BoundingRect(c);
            double aspect = box.Width / (double)Math.Max(1, box.Height);
            if (aspect is < 0.55 or > 1.85)
                continue;
            dotCenters.Add(new Point2d(box.X + box.Width / 2.0, box.Y + box.Height / 2.0));
        }

        if (dotCenters.Count < 3)
            return false;

        dotCenters.Sort((a, b) => a.X.CompareTo(b.X));
        for (int i = 0; i <= dotCenters.Count - 3; i++)
        {
            var d0 = dotCenters[i];
            var d1 = dotCenters[i + 1];
            var d2 = dotCenters[i + 2];

            double ySpan = Math.Max(Math.Abs(d0.Y - d1.Y), Math.Abs(d1.Y - d2.Y));
            double gap1 = d1.X - d0.X;
            double gap2 = d2.X - d1.X;
            if (ySpan <= Math.Max(4.0, roi.Height * 0.18) &&
                gap1 >= 4.0 && gap2 >= 4.0 &&
                Math.Abs(gap1 - gap2) <= Math.Max(6.0, Math.Max(gap1, gap2) * 0.45))
            {
                return true;
            }
        }

        return false;
    }
}

public enum AutoPickCategory
{
    Unknown,
    NormalPick,
    MatureCropHarvest,
    Snowball
}

public sealed record AutoPickFilterOptions
{
    public bool EnableNormalPick { get; init; } = true;
    public bool EnableMatureCropHarvest { get; init; } = true;
    public bool EnableSnowballPick { get; init; }
    public IReadOnlyList<string>? CustomWhitelist { get; init; }
    public IReadOnlyList<string>? CustomBlacklist { get; init; }
}

public readonly record struct AutoPickFilterDecision(
    bool ShouldPick,
    AutoPickCategory Category,
    string Reason,
    string MatchedRule);

/// <summary>
/// Granular 3-toggle auto-pick filter (NormalPick / MatureCropHarvest / Snowball)
/// with externalized item whitelist/blacklist evaluation.
/// </summary>
public static class AutoPickFilterController
{
    public static AutoPickFilterDecision Evaluate(
        string? recognizedText,
        AutoPickFilterOptions options,
        AutoPickRuleConfig? rules = null)
    {
        string text = (recognizedText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
            return new AutoPickFilterDecision(false, AutoPickCategory.Unknown, "未识别到交互文本", string.Empty);

        var cfg = rules ?? ResidentAssistRulesLoader.Load().AutoPick;

        // 1. Item blacklist check (JSON + user custom).
        var blacklist = CombineRules(cfg.ItemBlacklist, options.CustomBlacklist);
        string? hitBlack = FindMatch(text, blacklist);
        if (hitBlack is not null)
        {
            return new AutoPickFilterDecision(false, AutoPickCategory.Unknown, $"命中物品黑名单：{hitBlack}", hitBlack);
        }

        // 2. Categorize action: Snowball BEFORE NormalPick so "拾取雪球" is not misclassified as generic "拾取".
        AutoPickCategory category = ClassifyCategory(text, cfg, out string matchedCategoryWord);
        if (category == AutoPickCategory.Unknown)
        {
            return new AutoPickFilterDecision(false, category, "未匹配任何拾取动作关键词", string.Empty);
        }

        bool categoryEnabled = category switch
        {
            AutoPickCategory.NormalPick => options.EnableNormalPick,
            AutoPickCategory.MatureCropHarvest => options.EnableMatureCropHarvest,
            AutoPickCategory.Snowball => options.EnableSnowballPick,
            _ => false
        };

        if (!categoryEnabled)
        {
            return new AutoPickFilterDecision(false, category, $"分类开关未启用：{category}", matchedCategoryWord);
        }

        // 3. Item whitelist check (if configured, recognized text must match at least one whitelisted item).
        var whitelist = CombineRules(cfg.ItemWhitelist, options.CustomWhitelist);
        if (whitelist.Count > 0)
        {
            string? hitWhite = FindMatch(text, whitelist);
            if (hitWhite is null)
            {
                return new AutoPickFilterDecision(false, category, "未命中自定义物品白名单", string.Empty);
            }

            return new AutoPickFilterDecision(true, category, $"命中白名单：{hitWhite}", hitWhite);
        }

        return new AutoPickFilterDecision(true, category, $"允许执行 {category}", matchedCategoryWord);
    }

    private static AutoPickCategory ClassifyCategory(string text, AutoPickRuleConfig cfg, out string matchedWord)
    {
        string? snow = FindMatch(text, cfg.SnowballKeywords);
        if (snow is not null)
        {
            matchedWord = snow;
            return AutoPickCategory.Snowball;
        }

        string? harvest = FindMatch(text, cfg.HarvestKeywords);
        if (harvest is not null)
        {
            matchedWord = harvest;
            return AutoPickCategory.MatureCropHarvest;
        }

        string? normal = FindMatch(text, cfg.NormalPickKeywords);
        if (normal is not null)
        {
            matchedWord = normal;
            return AutoPickCategory.NormalPick;
        }

        matchedWord = string.Empty;
        return AutoPickCategory.Unknown;
    }

    private static List<string> CombineRules(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        var list = new List<string>();
        if (a is not null)
            list.AddRange(a.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
        if (b is not null)
            list.AddRange(b.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
        return list;
    }

    private static string? FindMatch(string text, IReadOnlyList<string> keywords)
    {
        for (int i = 0; i < keywords.Count; i++)
        {
            string kw = keywords[i];
            if (!string.IsNullOrWhiteSpace(kw) &&
                text.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return kw.Trim();
            }
        }
        return null;
    }
}

public enum SafeEatAction
{
    None,
    BlockedByPrecheck,
    PressZToEat,
    ConfirmFullStaminaPopup,
    StopOutOfFood,
    StopBagFull
}

public readonly record struct SafeEatPrecheckContext(
    bool IsToolAnimationActive,
    bool HasBlockingPopup,
    bool IsFullStaminaPopupVisible = false,
    bool IsBagFullNoticeVisible = false);

/// <summary>
/// Dual pre-check evaluator for safe auto-eating:
/// verifies no active tool animation and no blocking popup before pressing Z,
/// handles full-stamina confirmation popups, and halts safely on out-of-food or full-bag states.
/// </summary>
public static class SafeAutoEatGuard
{
    public static SafeEatAction Evaluate(StaminaWarningResult observation, SafeEatPrecheckContext context)
    {
        if (observation.IsNoFoodToast)
            return SafeEatAction.StopOutOfFood;

        if (context.IsBagFullNoticeVisible)
            return SafeEatAction.StopBagFull;

        if (context.IsFullStaminaPopupVisible)
            return SafeEatAction.ConfirmFullStaminaPopup;

        if (!observation.IsPouchEmptyIcon)
            return SafeEatAction.None;

        if (context.IsToolAnimationActive || context.HasBlockingPopup)
            return SafeEatAction.BlockedByPrecheck;

        return SafeEatAction.PressZToEat;
    }
}

/// <summary>
/// Resident auto-jump controller: monitors right-side jump prompt via JumpPromptDetector and taps Space with cooldown.
/// </summary>
public sealed class AutoJumpController
{
    public const long DefaultCooldownMs = 650;

    private readonly Func<bool> _tapSpace;
    private readonly Func<long> _clockMs;
    private readonly long _cooldownMs;
    private long _lastJumpTickMs = long.MinValue;

    public AutoJumpController(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        long cooldownMs = DefaultCooldownMs,
        Func<long>? clockMs = null)
        : this(
            () => AutomationInputHelper.TryTapKey(processDetector, inputOwner, "Space", holdMs: 40),
            cooldownMs,
            clockMs)
    {
    }

    public AutoJumpController(
        Func<bool> tapSpace,
        long cooldownMs = DefaultCooldownMs,
        Func<long>? clockMs = null)
    {
        _tapSpace = tapSpace ?? throw new ArgumentNullException(nameof(tapSpace));
        _cooldownMs = Math.Max(150, cooldownMs);
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public bool TryJumpIfPromptVisible(Mat? frame)
    {
        if (frame is null || frame.Empty())
            return false;

        var result = JumpPromptDetector.Detect(frame);
        return TryJumpIfPromptVisible(result);
    }

    public bool TryJumpIfPromptVisible(JumpPromptResult prompt)
    {
        if (!prompt.CanJump)
            return false;

        long now = _clockMs();
        if (_lastJumpTickMs != long.MinValue && now - _lastJumpTickMs < _cooldownMs)
            return false;

        if (_tapSpace())
        {
            _lastJumpTickMs = now;
            return true;
        }

        return false;
    }

    public void ResetCooldown() => _lastJumpTickMs = long.MinValue;
}

#endregion
