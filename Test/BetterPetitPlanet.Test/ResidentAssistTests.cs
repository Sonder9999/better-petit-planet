using System;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class ResidentAssistTests
{
    [Fact]
    public void ResidentAssistRulesLoader_LoadsExternalJsonViaAppPathResolver()
    {
        string? resolvedPath = ResidentAssistRulesLoader.ResolveRulesPath();
        Assert.False(string.IsNullOrWhiteSpace(resolvedPath));

        var rules = ResidentAssistRulesLoader.Load();
        Assert.NotEmpty(rules.Dialogue.NeighborMenuBlacklist);
        Assert.Contains("聊一聊", rules.Dialogue.NeighborMenuBlacklist);
        Assert.Contains("送礼", rules.Dialogue.NeighborMenuBlacklist);
        Assert.Contains("聚餐", rules.Dialogue.NeighborMenuBlacklist);
        Assert.NotEmpty(rules.AutoPick.NormalPickKeywords);
        Assert.NotEmpty(rules.AutoPick.HarvestKeywords);
        Assert.NotEmpty(rules.AutoPick.SnowballKeywords);
        Assert.NotEmpty(rules.Cooking.HighQualityPopupKeywords);
        Assert.Equal(200, rules.Scheduler.ForegroundIdleIntervalMs);
        Assert.Equal(500, rules.Scheduler.BackgroundIdleIntervalMs);
        Assert.InRange(rules.Scheduler.ActiveIntervalMs, 50, 80);
    }

    [Fact]
    public void NeighborDialogueGuard_PausesOnBlacklistedMenusOptionCapsuleAndWaitingDots()
    {
        var rules = ResidentAssistRulesLoader.Load().Dialogue;
        using var cleanFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(220, 232, 240));

        // 1) Blacklisted neighbor menu keywords immediately pause advancement
        foreach (string menuText in new[] { "有事找你", "聊一聊", "送礼", "聚餐", "一起去玩", "玩小游戏", "查看指南" })
        {
            var res = NeighborDialogueGuard.Evaluate(cleanFrame, menuText, rules);
            Assert.Equal(DialogueGuardAction.PauseBlacklistedMenu, res.Action);
            Assert.False(string.IsNullOrEmpty(res.MatchedKeyword));
        }

        // 2) Right-side charcoal option capsule triggers pause even without OCR text
        using var capsuleFrame = cleanFrame.Clone();
        Cv2.Rectangle(capsuleFrame, new Rect(1280, 520, 320, 56), new Scalar(42, 42, 46), -1);
        var capsuleRes = NeighborDialogueGuard.Evaluate(capsuleFrame, string.Empty, rules);
        Assert.Equal(DialogueGuardAction.PauseRightOptionCapsule, capsuleRes.Action);
        Assert.True(capsuleRes.HasRightOptionCapsule);

        // 3) Bottom 3-dot waiting indicator triggers pause
        using var dotsFrame = cleanFrame.Clone();
        Cv2.Circle(dotsFrame, new Point(935, 1008), 5, new Scalar(48, 52, 60), -1);
        Cv2.Circle(dotsFrame, new Point(960, 1008), 5, new Scalar(48, 52, 60), -1);
        Cv2.Circle(dotsFrame, new Point(985, 1008), 5, new Scalar(48, 52, 60), -1);
        var dotsRes = NeighborDialogueGuard.Evaluate(dotsFrame, string.Empty, rules);
        Assert.Equal(DialogueGuardAction.PauseBottomWaitingDots, dotsRes.Action);
        Assert.True(dotsRes.HasBottomWaitingDots);

        // 4) Normal non-option dialogue frame allows advancing
        var allowRes = NeighborDialogueGuard.Evaluate(cleanFrame, "今天天气真不错", rules);
        Assert.Equal(DialogueGuardAction.AllowAdvance, allowRes.Action);
    }

    [Fact]
    public void AutoPickFilterController_ThreeIndependentSwitches_IsolatesNormalHarvestAndSnowball()
    {
        var rules = ResidentAssistRulesLoader.Load().AutoPick;

        // Default: NormalPick=true, Harvest=true, Snowball=false
        var defaultOpts = new AutoPickFilterOptions
        {
            EnableNormalPick = true,
            EnableMatureCropHarvest = true,
            EnableSnowballPick = false
        };

        var normalOk = AutoPickFilterController.Evaluate("拾取 苹果", defaultOpts, rules);
        Assert.True(normalOk.ShouldPick);
        Assert.Equal(AutoPickCategory.NormalPick, normalOk.Category);

        var harvestOk = AutoPickFilterController.Evaluate("采摘 成熟番茄", defaultOpts, rules);
        Assert.True(harvestOk.ShouldPick);
        Assert.Equal(AutoPickCategory.MatureCropHarvest, harvestOk.Category);

        // Snowball must NOT leak through NormalPick even though "拾取雪球" contains "拾取"
        var snowballBlocked = AutoPickFilterController.Evaluate("拾取雪球", defaultOpts, rules);
        Assert.False(snowballBlocked.ShouldPick);
        Assert.Equal(AutoPickCategory.Snowball, snowballBlocked.Category);

        // Enabling only Snowball allows snowball and blocks normal/harvest
        var snowOnly = new AutoPickFilterOptions
        {
            EnableNormalPick = false,
            EnableMatureCropHarvest = false,
            EnableSnowballPick = true
        };
        Assert.True(AutoPickFilterController.Evaluate("拾取雪球", snowOnly, rules).ShouldPick);
        Assert.False(AutoPickFilterController.Evaluate("拾取 苹果", snowOnly, rules).ShouldPick);
        Assert.False(AutoPickFilterController.Evaluate("采摘 成熟番茄", snowOnly, rules).ShouldPick);
    }

    [Fact]
    public void AutoPickFilterController_WhitelistAndBlacklist_FiltersItemsDeterministically()
    {
        var rules = ResidentAssistRulesLoader.Load().AutoPick;

        // External JSON blacklist skips default clutter ("杂草")
        var defaultOpts = new AutoPickFilterOptions
        {
            EnableNormalPick = true,
            EnableMatureCropHarvest = true,
            EnableSnowballPick = true
        };
        Assert.False(AutoPickFilterController.Evaluate("拾取 杂草", defaultOpts, rules).ShouldPick);

        // Custom whitelist restricts allowed items; custom blacklist overrides even if in whitelist
        var customOpts = new AutoPickFilterOptions
        {
            EnableNormalPick = true,
            EnableMatureCropHarvest = true,
            EnableSnowballPick = false,
            CustomWhitelist = ["星露果", "松露"],
            CustomBlacklist = ["腐烂星露果"]
        };
        Assert.True(AutoPickFilterController.Evaluate("拾取 星露果", customOpts, rules).ShouldPick);
        Assert.False(AutoPickFilterController.Evaluate("拾取 普通石头", customOpts, rules).ShouldPick);
        Assert.False(AutoPickFilterController.Evaluate("拾取 腐烂星露果", customOpts, rules).ShouldPick);
    }

    [Fact]
    public void SafeAutoEatGuard_And_AutoJumpController_RespectPrechecksAndCooldown()
    {
        var emptyStamina = new StaminaWarningResult(false, IsPouchEmptyIcon: true, IsNoFoodToast: false, 0, 80, 0);
        var noFood = new StaminaWarningResult(true, IsPouchEmptyIcon: true, IsNoFoodToast: true, 0.55, 80, 0.85);

        // Dual pre-check blocks Z press during tool animation or blocking popup
        Assert.Equal(SafeEatAction.BlockedByPrecheck,
            SafeAutoEatGuard.Evaluate(emptyStamina, new SafeEatPrecheckContext(IsToolAnimationActive: true, HasBlockingPopup: false)));
        Assert.Equal(SafeEatAction.BlockedByPrecheck,
            SafeAutoEatGuard.Evaluate(emptyStamina, new SafeEatPrecheckContext(IsToolAnimationActive: false, HasBlockingPopup: true)));

        // Safe when clear
        Assert.Equal(SafeEatAction.PressZToEat,
            SafeAutoEatGuard.Evaluate(emptyStamina, new SafeEatPrecheckContext(IsToolAnimationActive: false, HasBlockingPopup: false)));

        // Full stamina popup / out of food / bag full handling
        Assert.Equal(SafeEatAction.ConfirmFullStaminaPopup,
            SafeAutoEatGuard.Evaluate(emptyStamina, new SafeEatPrecheckContext(false, false, IsFullStaminaPopupVisible: true)));
        Assert.Equal(SafeEatAction.StopOutOfFood,
            SafeAutoEatGuard.Evaluate(noFood, new SafeEatPrecheckContext(false, false)));
        Assert.Equal(SafeEatAction.StopBagFull,
            SafeAutoEatGuard.Evaluate(emptyStamina, new SafeEatPrecheckContext(false, false, IsBagFullNoticeVisible: true)));

        // AutoJumpController respects jump prompt & cooldown
        long nowMs = 1000;
        int spaceTaps = 0;
        var jump = new AutoJumpController(() => { spaceTaps++; return true; }, cooldownMs: 600, clockMs: () => nowMs);

        Assert.False(jump.TryJumpIfPromptVisible(new JumpPromptResult(false, 100)));
        Assert.True(jump.TryJumpIfPromptVisible(new JumpPromptResult(true, 8500)));
        Assert.Equal(1, spaceTaps);

        // Within cooldown -> suppressed
        nowMs = 1300;
        Assert.False(jump.TryJumpIfPromptVisible(new JumpPromptResult(true, 8500)));
        Assert.Equal(1, spaceTaps);

        // Past cooldown -> fires again
        nowMs = 1700;
        Assert.True(jump.TryJumpIfPromptVisible(new JumpPromptResult(true, 8500)));
        Assert.Equal(2, spaceTaps);
    }

    [Fact]
    public void ResidentAssistCoordinator_AdaptiveScheduler_ScalesBetweenIdleAndActiveFrequencies()
    {
        var rules = ResidentAssistRulesLoader.Load();
        long nowMs = 10_000;
        var coordinator = new ResidentAssistCoordinator(rules, clockMs: () => nowMs);

        // Foreground idle -> 200ms
        Assert.Equal(200, coordinator.ComputeNextIntervalMs(isForeground: true, hasActivity: false, nowMs));
        Assert.False(coordinator.IsHighFrequencyActive);

        // Background idle -> 500ms
        Assert.Equal(500, coordinator.ComputeNextIntervalMs(isForeground: false, hasActivity: false, nowMs));
        Assert.False(coordinator.IsHighFrequencyActive);

        // Activity triggered in foreground -> escalates to 50-80ms
        int activeInterval = coordinator.ComputeNextIntervalMs(isForeground: true, hasActivity: true, nowMs);
        Assert.InRange(activeInterval, 50, 80);
        Assert.True(coordinator.IsHighFrequencyActive);

        // Still within active hold window -> stays high frequency
        nowMs += 600;
        Assert.Equal(activeInterval, coordinator.ComputeNextIntervalMs(isForeground: true, hasActivity: false, nowMs));
        Assert.True(coordinator.IsHighFrequencyActive);

        // Past active hold window -> steps down back to foreground 200ms idle
        nowMs += rules.Scheduler.ActiveHoldMs + 100;
        Assert.Equal(200, coordinator.ComputeNextIntervalMs(isForeground: true, hasActivity: false, nowMs));
        Assert.False(coordinator.IsHighFrequencyActive);

        // Background drops to 500ms
        Assert.Equal(500, coordinator.ComputeNextIntervalMs(isForeground: false, hasActivity: false, nowMs));
    }
}
