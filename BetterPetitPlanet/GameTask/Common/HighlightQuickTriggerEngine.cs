using System;
using BetterPetitPlanet.GameTask.AutoFishing;

namespace BetterPetitPlanet.GameTask.Common;

public enum ToolMismatchPolicy
{
    MatchOnly,
    AutoSwitch
}

public enum QuickTriggerAction
{
    None,
    ClickLeft,
    RequestToolSwitch
}

public readonly record struct QuickTriggerDecision(
    QuickTriggerAction Action,
    FishingToolType TargetTool,
    string Reason);

/// <summary>
/// Pure decision engine for semi-auto highlight-pin quick catching (ported from lab SDD #09).
/// Supports filtering to a specific target pin (Bug or BeachCreature) with click & tool-switch cooldowns.
/// </summary>
public sealed class HighlightQuickTriggerEngine
{
    private readonly HighlightPinType _expectedPin;
    private readonly FishingToolType _expectedTool;
    private readonly long _cooldownMs;
    private readonly long _switchCooldownMs;
    private long? _lastClickMs;
    private long? _lastSwitchMs;

    public ToolMismatchPolicy Policy { get; set; }

    public HighlightQuickTriggerEngine(
        HighlightPinType expectedPin,
        FishingToolType expectedTool,
        ToolMismatchPolicy policy = ToolMismatchPolicy.MatchOnly,
        long cooldownMs = 400,
        long switchCooldownMs = 1200)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cooldownMs);
        ArgumentOutOfRangeException.ThrowIfNegative(switchCooldownMs);
        _expectedPin = expectedPin;
        _expectedTool = expectedTool;
        Policy = policy;
        _cooldownMs = cooldownMs;
        _switchCooldownMs = switchCooldownMs;
    }

    public QuickTriggerDecision Evaluate(
        GameSceneState scene,
        FishingToolType currentTool,
        HighlightPinResult pin,
        long nowMs)
    {
        if (scene != GameSceneState.WorldPlayable)
            return new QuickTriggerDecision(QuickTriggerAction.None, FishingToolType.Unknown, "非世界可交互态");

        if (pin.PinType != _expectedPin)
            return new QuickTriggerDecision(QuickTriggerAction.None, FishingToolType.Unknown, "未检出目标高亮标");

        if (currentTool != _expectedTool)
        {
            if (Policy != ToolMismatchPolicy.AutoSwitch)
                return new QuickTriggerDecision(QuickTriggerAction.None, _expectedTool, $"当前手持{CommonPerceptionPipeline.FormatToolShort(currentTool)}，非{CommonPerceptionPipeline.FormatToolShort(_expectedTool)}");

            if (IsCoolingDown(_lastSwitchMs, nowMs, _switchCooldownMs))
                return new QuickTriggerDecision(QuickTriggerAction.None, _expectedTool, "工具切换冷却中");

            _lastSwitchMs = nowMs;
            return new QuickTriggerDecision(QuickTriggerAction.RequestToolSwitch, _expectedTool, $"自动切换至{CommonPerceptionPipeline.FormatToolShort(_expectedTool)}");
        }

        if (IsCoolingDown(_lastClickMs, nowMs, _cooldownMs))
            return new QuickTriggerDecision(QuickTriggerAction.None, _expectedTool, "捕获点击冷却中");

        _lastClickMs = nowMs;
        return new QuickTriggerDecision(QuickTriggerAction.ClickLeft, _expectedTool, "工具匹配且命中高亮标，立即捕获");
    }

    public void Reset()
    {
        _lastClickMs = null;
        _lastSwitchMs = null;
    }

    private static bool IsCoolingDown(long? previous, long now, long duration) =>
        previous is long last && (now < last || unchecked((ulong)(now - last)) < (ulong)duration);
}
