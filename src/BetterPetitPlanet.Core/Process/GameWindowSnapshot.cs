using System.Drawing;

namespace BetterPetitPlanet.Core.Process;

/// <summary>Window identity and client bounds in physical screen pixels.</summary>
public readonly record struct GameWindowSnapshot(
    nint Handle, uint ProcessId, Rectangle ClientScreenRect, double DPIScale, bool IsMinimized, bool IsForeground)
{
    public bool HasWindow => Handle != 0;
    public bool CanCapture => HasWindow && !IsMinimized && ClientScreenRect.Width > 0 && ClientScreenRect.Height > 0;
    public bool AcceptsInput => CanCapture && IsForeground;

    public bool HasSameClientGeometry(in GameWindowSnapshot other) => Handle == other.Handle &&
        ProcessId == other.ProcessId && ClientScreenRect == other.ClientScreenRect && DPIScale == other.DPIScale;
}

public interface IGameWindowMonitor
{
    GameWindowSnapshot GetSnapshot();
}
