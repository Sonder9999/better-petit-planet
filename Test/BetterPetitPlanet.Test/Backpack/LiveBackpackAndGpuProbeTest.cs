using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.Backpack;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.Backpack;

public sealed class LiveBackpackAndGpuProbeTest(ITestOutputHelper output)
{
    [Fact]
    public void LiveGpuDirectMlProbe()
    {
        if (Environment.GetEnvironmentVariable("BPP_LIVE_GPU_PROBE") != "1")
            return;

        string modelPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "Yolo", "tree_v2.onnx");
        output.WriteLine($"ModelExists={File.Exists(modelPath)} Path={modelPath}");
        using var dummy = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(80, 120, 60));

        for (int devId = 0; devId <= 2; devId++)
        {
            var sw = Stopwatch.StartNew();
            using var det = new DirectMlYoloDetector(YoloModelCatalog.Tree, null, modelPath, devId);
            sw.Stop();
            var swInf = Stopwatch.StartNew();
            var boxes = det.Detect(dummy);
            swInf.Stop();
            output.WriteLine($"Device[{devId}]: Provider={det.ExecutionProviderName} Available={det.IsAvailable} InitMs={sw.ElapsedMilliseconds} InfMs={swInf.ElapsedMilliseconds} Boxes={boxes.Count}");
        }
    }

    [Fact]
    public async Task LiveBackpackFullScan()
    {
        if (Environment.GetEnvironmentVariable("BPP_LIVE_BACKPACK") != "1")
            return;

        string dataDir = Environment.GetEnvironmentVariable("BPP_BACKPACK_DATA_DIR")
            ?? Path.Combine(AppContext.BaseDirectory, "data");
        string modeRaw = Environment.GetEnvironmentVariable("BPP_BACKPACK_MODE") ?? "offline";
        string openKey = Environment.GetEnvironmentVariable("BPP_BACKPACK_KEY") ?? "E";
        bool closeAfter = Environment.GetEnvironmentVariable("BPP_BACKPACK_CLOSE") != "0";

        var assets = BackpackScanner.InspectAssets(dataDir);
        output.WriteLine($"ASSETS: HasDataset={assets.HasDataset} DatasetTemplates={assets.DatasetTemplates} CatalogItems={assets.CatalogItems} RuntimePrototypes={assets.RuntimePrototypes} DataDir={dataDir}");

        var cfg = new ConfigService();
        var detector = new GameProcessDetector(cfg);
        IntPtr hwnd = detector.FindMainWindowHandle();
        Assert.True(hwnd != IntPtr.Zero, "PetitPlanet window not found.");
        detector.ActivateGameWindow();
        await Task.Delay(500);
        detector.IsGameForegroundCached();

        var rect = AutomationFrameHelper.ReadClientRect(hwnd);
        output.WriteLine($"WINDOW: HWND={hwnd} Client={rect.Width}x{rect.Height} FG={detector.IsGameForegroundCached()}");

        var mode = modeRaw.Equals("hybrid", StringComparison.OrdinalIgnoreCase)
            ? BackpackScanMode.CaptureAndClickUncertain
            : BackpackScanMode.CaptureFirstOffline;

        var options = new BackpackScanOptions
        {
            OpenKey = openKey,
            ScanMode = mode,
            UseGameAssetSeeds = true
        };

        var catalog = new BackpackCatalog(
            richDirectory: Path.Combine(dataDir, "cache", "gameta-rich"),
            legacyDirectory: Path.Combine(dataDir, "cache", "gameta"),
            itemTablePath: Path.Combine(dataDir, "backpack_assets", "items_full.json"));
        var ocr = new CompositeBackpackTextRecognizer();
        var session = new BackpackSession(detector);
        var scanner = new BackpackScanner(session, catalog, ocr, dataDir);

        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var progress = new Progress<BackpackScanProgress>(p =>
        {
            output.WriteLine($"[PROGRESS {sw.Elapsed.TotalSeconds:F1}s] {p.Stage}: {p.Detail} (id={p.IdentifiedSlots} unk={p.UnknownSlots})");
        });

        var prevGuard = HardwareInputSimulator.PhysicalKeyGuard;
        HardwareInputSimulator.PhysicalKeyGuard = (_, _, _) => false;
        bool shouldClose = false;
        try
        {
            var result = await scanner.ScanAsync(options, progress, cts.Token);
            shouldClose = closeAfter;
            sw.Stop();
            output.WriteLine($"SCAN_DONE: Mode={mode} Elapsed={sw.Elapsed.TotalSeconds:F2}s Slots={result.Slots.Count} Identified={result.IdentifiedCount} Unknown={result.UnknownCount} FastPath={result.FastPathRate:P1} Coins={result.Coins} Totals={result.Totals.Length} DiagDir={result.DiagnosticsDirectory}");

            foreach (var g in result.Slots.GroupBy(s => s.Key.TabId).OrderBy(g => g.Key))
            {
                int id = g.Count(s => s.Item != null);
                int unk = g.Count(s => s.Item == null);
                int qtyMissing = g.Count(s => !s.Quantity.Count.HasValue);
                output.WriteLine($"  TAB {g.Key}: slots={g.Count()} id={id} unk={unk} qtyMissing={qtyMissing}");
            }

            foreach (var p in result.PendingSlots.Take(25))
            {
                string top1 = p.Match.Top1 != null ? $"{p.Match.Top1.Item.Name}:{p.Match.Top1.Score:F3}" : "none";
                string top2 = p.Match.Top2 != null ? $"{p.Match.Top2.Item.Name}:{p.Match.Top2.Score:F3}" : "none";
                output.WriteLine($"  PENDING [{p.Key.TabId} r={p.Key.LogicalRow} c={p.Key.Col}] qty={p.Quantity.Count} top1={top1} top2={top2} hard={p.Match.Hardened} clicked={p.Clicked} rawOcr={p.Name.RawOcrText}");
            }
        }
        finally
        {
            if (shouldClose)
            {
                var owner = new InputOwner("BackpackTestClose");
                try
                {
                    ushort scan = HardwareInputSimulator.GetScancode("Escape");
                    ushort vk = HardwareInputSimulator.GetVirtualKey("Escape");
                    HardwareInputSimulator.SendKey(owner, scan, vk, false);
                    await Task.Delay(50);
                }
                finally
                {
                    HardwareInputSimulator.ReleaseOwnedKeys(owner);
                }
            }
            var snap = HardwareInputSimulator.CapturePublishedSnapshot();
            output.WriteLine($"INPUT_GUARD: {JsonSerializer.Serialize(snap)}");
            HardwareInputSimulator.PhysicalKeyGuard = prevGuard;
        }
    }
}
