using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameCapture;

public static class GameCaptureRegistry
{
    private static readonly Dictionary<string, (CaptureEngineInfo Info, Func<IGameCapture> Factory)> _engines = new(StringComparer.OrdinalIgnoreCase);

    static GameCaptureRegistry()
    {
        // 注册 WindowsGraphicsCapture 引擎（Win10/Win11 推荐硬件级捕获）
        Register(
            new CaptureEngineInfo
            {
                Name = "WindowsGraphicsCapture",
                DisplayName = "WindowsGraphicsCapture",
                Description = "Windows 10/11 硬件加速捕获（流畅、高性能、低延迟）",
                IsSupported = true
            },
            () => new Graphics.GraphicsCapture()
        );

        // 注册 PrintWindow 引擎（Win32 专用兼容引擎，支持自动黑屏回退至 BitBlt）
        Register(
            new CaptureEngineInfo
            {
                Name = "PrintWindow",
                DisplayName = "PrintWindow",
                Description = "Win32 PrintWindow 兼容模式（稳定抗遮挡，DirectX 硬件窗口适配）",
                IsSupported = true
            },
            () => new Engines.PrintWindow.PrintWindowCapture()
        );

        // 注册独立纯 GDI BitBlt 兼容引擎（供老旧驱动/核显环境排查使用）
        Register(
            new CaptureEngineInfo
            {
                Name = "BitBlt",
                DisplayName = "BitBlt",
                Description = "Win32 纯 GDI BitBlt 兼容模式（老旧驱动与核显环境排查专用）",
                IsSupported = true
            },
            () => new BitBlt.BitBltCapture()
        );
    }

    public static void Register(CaptureEngineInfo info, Func<IGameCapture> factory)
    {
        _engines[info.Name] = (info, factory);
    }

    public static IReadOnlyList<string> AvailableEngineNames => _engines.Keys.ToList();

    public static IReadOnlyList<CaptureEngineInfo> AvailableEngines => _engines.Values.Select(v => v.Info).ToList();

    public static IGameCapture Create(string? engineName)
    {
        if (string.IsNullOrWhiteSpace(engineName))
        {
            return _engines["WindowsGraphicsCapture"].Factory();
        }

        if (_engines.TryGetValue(engineName, out var entry))
        {
            return entry.Factory();
        }

        // 默认回退
        return _engines["WindowsGraphicsCapture"].Factory();
    }
}
