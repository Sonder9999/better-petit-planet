using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.RhythmGame;

/// <summary>
/// Routes rhythm game key presses (W/A/D) through BetterPetitPlanet's HardwareInputSimulator
/// under a dedicated InputOwner, reusing foreground guards and cooperative shutdown release.
/// </summary>
public sealed class RhythmHardwareKeyOutput : IRhythmKeyOutput
{
    private readonly GameProcessDetector _processDetector;
    private readonly ILogger? _logger;
    private readonly InputOwner _owner = new("RhythmGame");

    public RhythmHardwareKeyOutput(GameProcessDetector processDetector, ILogger? logger = null)
    {
        _processDetector = processDetector;
        _logger = logger;
    }

    public bool IsTargetForeground => _processDetector.IsGameForegroundCached();

    public async Task PressAsync(RhythmCueKind kind, int holdMilliseconds, CancellationToken cancellationToken)
    {
        string keyName = kind switch
        {
            RhythmCueKind.W => "W",
            RhythmCueKind.A => "A",
            RhythmCueKind.D => "D",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "音游仅允许发送 W/A/D 按键。")
        };

        if (!IsTargetForeground || cancellationToken.IsCancellationRequested) return;

        ushort scancode = HardwareInputSimulator.GetScancode(keyName);
        ushort vk = HardwareInputSimulator.GetVirtualKey(keyName);
        if (scancode == 0 && vk == 0) return;

        bool sentDown = HardwareInputSimulator.SendKey(_owner, scancode, vk, isKeyUp: false);
        if (!sentDown)
        {
            _logger?.LogWarning("[RhythmGame] SendInput 按下 {Key} 未生效（可能非前台或权限不足）", keyName);
            return;
        }

        try
        {
            await Task.Delay(Math.Clamp(holdMilliseconds, 15, 250), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            HardwareInputSimulator.SendKey(_owner, scancode, vk, isKeyUp: true);
        }
    }

    public void ReleaseAll()
    {
        HardwareInputSimulator.ReleaseOwnedKeys(_owner);
    }
}
