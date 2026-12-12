using System;
using System.Diagnostics;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.AutoPick;

/// <summary>
/// 密集花田连采状态追踪器：
/// 专门解决密集花田连续采集多个相同名称目标（如连续 5 朵野菊花）时的漏采与防抖问题，
/// 并支持智能拾取模式下的连续密集判定（单个单击，连续自动切换长按，离开后自动回落）。
/// </summary>
public sealed class AutoPickStateTracker
{
    private bool _isArmed = true;
    private int _consecutiveAbsenceFrames;
    private long _lastTriggerTimestamp;
    private bool _isSmartClusterActive;
    private readonly int _reArmSafetyTimeoutMs;

    public bool IsArmed => _isArmed;
    public int ConsecutiveAbsenceFrames => _consecutiveAbsenceFrames;
    public bool IsSmartClusterActive => _isSmartClusterActive;

    public AutoPickStateTracker(int reArmSafetyTimeoutMs = 300)
    {
        _reArmSafetyTimeoutMs = reArmSafetyTimeoutMs;
    }

    /// <summary>
    /// 根据当前帧的视觉/OCR提示存在状态和按键冷却状态，评估是否允许触发拾取。
    /// </summary>
    /// <param name="hasPrompt">当前帧是否存在可交互气泡</param>
    /// <param name="cooldownReady">按键输入通道是否已完全冷却就绪</param>
    /// <returns>若可以立即触发拾取则返回 true</returns>
    public bool ShouldTrigger(bool hasPrompt, bool cooldownReady)
    {
        if (!hasPrompt)
        {
            _consecutiveAbsenceFrames++;
            if (_consecutiveAbsenceFrames >= 1)
            {
                // 观察到前一朵花采集后交互提示消失的下降沿波形，重新上膛
                _isArmed = true;
            }
            return false;
        }

        // 当前帧有提示，复位连续无提示帧计数器
        _consecutiveAbsenceFrames = 0;

        // 如果按键通道尚在物理按下或冷却中，暂不触发
        if (!cooldownReady)
        {
            return false;
        }

        // 若尚未上膛，检测安全兜底超时（防止极密集多花无缝重叠导致气泡未降至阈值下）
        if (!_isArmed)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedMs = (double)(now - _lastTriggerTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs >= _reArmSafetyTimeoutMs)
            {
                _isArmed = true;
            }
        }

        return _isArmed;
    }

    /// <summary>
    /// 根据当前模式和近期拾取间隔决定本次交互是否使用长按拾取。
    /// </summary>
    public bool ShouldUseHold(
        AutoPickTriggerMode mode,
        int smartClusterWindowMs = 2200,
        int smartClusterDecayMs = 4000,
        long? nowTimestamp = null)
    {
        switch (mode)
        {
            case AutoPickTriggerMode.SingleTap:
                _isSmartClusterActive = false;
                return false;

            case AutoPickTriggerMode.AlwaysHold:
                return true;

            case AutoPickTriggerMode.Smart:
            default:
            {
                if (_lastTriggerTimestamp == 0)
                {
                    _isSmartClusterActive = false;
                    return false;
                }

                long now = nowTimestamp ?? Stopwatch.GetTimestamp();
                double elapsedMs = Math.Max(0, (now - _lastTriggerTimestamp) * 1000.0 / Stopwatch.Frequency);

                if (_isSmartClusterActive)
                {
                    if (elapsedMs <= smartClusterDecayMs)
                    {
                        return true;
                    }

                    _isSmartClusterActive = false;
                    return false;
                }

                if (elapsedMs <= smartClusterWindowMs)
                {
                    _isSmartClusterActive = true;
                    return true;
                }

                return false;
            }
        }
    }

    /// <summary>
    /// 当一次拾取被确认触发后记录状态，进入待退出或等待波形下降状态。
    /// </summary>
    public void RecordTrigger(long? timestamp = null)
    {
        _isArmed = false;
        _consecutiveAbsenceFrames = 0;
        _lastTriggerTimestamp = timestamp ?? Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// 重置追踪器状态（如失焦、功能禁用或手动切换时调用）。
    /// </summary>
    public void Reset()
    {
        _isArmed = true;
        _consecutiveAbsenceFrames = 0;
        _lastTriggerTimestamp = 0;
        _isSmartClusterActive = false;
    }
}
