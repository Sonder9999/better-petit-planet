using System;
using System.Threading;

namespace BetterPetitPlanet.GameTask;

/// <summary>
/// 跨模块优先级闸门。
/// 自动钓鱼进入「提竿 / 收线」这类毫秒级关键阶段时置位；赶海、捉虫等半自动模块在该期间
/// 暂停截图与键鼠输入，避免抢占 GDI 截图与 CPU 把钓鱼的 8ms 控线节奏拖垮。
/// 只做「让出」，不改变任何模块自身的启停状态。
/// </summary>
public static class AutomationPriorityGate
{
    /// <summary>安全兜底：持有方若异常未释放，超过该时长后不再阻塞其它模块。</summary>
    private const long MaxHoldMs = 120_000;

    private static int _fishingCritical;
    private static long _heldSinceMs;

    /// <summary>自动钓鱼是否正处于提竿 / 收线关键阶段。</summary>
    public static bool IsFishingCritical
    {
        get
        {
            if (Volatile.Read(ref _fishingCritical) == 0)
                return false;

            long since = Volatile.Read(ref _heldSinceMs);
            if (since > 0 && Environment.TickCount64 - since > MaxHoldMs)
            {
                SetFishingCritical(false);
                return false;
            }

            return true;
        }
    }

    /// <summary>关键阶段已持续的毫秒数；未持有时为 0。</summary>
    public static long HeldMs
    {
        get
        {
            long since = Volatile.Read(ref _heldSinceMs);
            return IsFishingCritical ? Math.Max(0, Environment.TickCount64 - since) : 0;
        }
    }

    /// <summary>由自动钓鱼在进入 / 退出关键阶段时调用，重复调用幂等。</summary>
    public static void SetFishingCritical(bool critical)
    {
        if (critical)
        {
            if (Interlocked.Exchange(ref _fishingCritical, 1) == 0)
                Volatile.Write(ref _heldSinceMs, Environment.TickCount64);
            return;
        }

        Interlocked.Exchange(ref _fishingCritical, 0);
    }
}
