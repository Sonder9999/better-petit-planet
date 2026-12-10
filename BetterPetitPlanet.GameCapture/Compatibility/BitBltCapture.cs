using BetterPetitPlanet.GameCapture.Engines.PrintWindow;

namespace BetterPetitPlanet.GameCapture.BitBlt;

/// <summary>
/// 独立纯 GDI BitBlt 捕获模式，供老旧驱动或核显环境排查使用。
/// </summary>
public class BitBltCapture : PrintWindowCapture
{
    public BitBltCapture() : base(usePureBitBlt: true)
    {
    }
}
