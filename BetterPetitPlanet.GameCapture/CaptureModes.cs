using System;
using System.ComponentModel;

namespace BetterPetitPlanet.GameCapture;

public enum CaptureModes
{
    [Description("PrintWindow")]
    PrintWindow = 0,

    [Description("WindowsGraphicsCapture")]
    WindowsGraphicsCapture = 1,

    [Description("WindowsGraphicsCapture (HDR)")]
    WindowsGraphicsCaptureHdr = 2,

    [Description("BitBlt")]
    BitBlt = 3,
}
