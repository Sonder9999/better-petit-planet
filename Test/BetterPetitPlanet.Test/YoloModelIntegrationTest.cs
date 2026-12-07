using System;
using System.Diagnostics;
using System.IO;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test;

public sealed class YoloModelIntegrationTest(ITestOutputHelper output)
{
    [Fact]
    public void AllFiveYoloModels_ResolveRelativeToAppDir_AndInferWithoutError()
    {
        using var manager = new YoloModelManager();
        using var dummyFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(80, 120, 60));

        string expectedRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "Yolo"));

        foreach (var spec in YoloModelCatalog.All)
        {
            string? resolvedPath = DirectMlYoloDetector.ResolveModelPath(spec);
            if (resolvedPath is null)
            {
                output.WriteLine($"[YOLO] Skipped {spec.Id}: {spec.FileName} not present under {expectedRoot}");
                continue;
            }

            Assert.StartsWith(
                Path.GetFullPath(AppContext.BaseDirectory),
                Path.GetFullPath(resolvedPath),
                StringComparison.OrdinalIgnoreCase);

            var detector = manager.GetOrLoad(spec.Kind);
            Assert.True(detector.IsAvailable, $"Failed to load ONNX session for {spec.Id}");

            // Warm run + timed run
            _ = detector.Detect(dummyFrame);
            var sw = Stopwatch.StartNew();
            var dets = detector.Detect(dummyFrame);
            sw.Stop();

            output.WriteLine($"[YOLO] {spec.Id} ({spec.InputSize}px, {spec.Classes.Count} cls) provider={detector.ExecutionProviderName} warm_infer={sw.Elapsed.TotalMilliseconds:0.0}ms dets={dets.Count}");
            Assert.NotNull(dets);
        }
    }

    [Fact]
    public void FishingYoloPipeline_UsesYoloBackendWhenModelPresent()
    {
        using var manager = new YoloModelManager();
        if (!manager.IsModelFilePresent(YoloModelKind.Fishing))
        {
            output.WriteLine("[Fishing YOLO] Skipped: fishing_v1.onnx not present under AppContext.BaseDirectory");
            return;
        }

        using var pipeline = new FishingPerceptionPipeline(
            enableLineRegionLock: true,
            preferGoldenShadow: true,
            yoloModels: manager);
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(140, 100, 40));

        var obs = pipeline.Analyze(frame, nowMs: 0, detectShadow: true);
        Assert.StartsWith("YOLO(", obs.SafeShadow.DetectorBackend, StringComparison.Ordinal);
        output.WriteLine($"[Fishing YOLO] Backend={obs.SafeShadow.DetectorBackend}, Dets={obs.SafeShadow.SafeYoloDetections.Count}");
    }
}
