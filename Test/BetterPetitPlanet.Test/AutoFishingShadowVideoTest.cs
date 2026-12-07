using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.AutoFishing;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test;

public sealed class AutoFishingShadowVideoTest(ITestOutputHelper output)
{
    private static string FishingAssetsRoot => TestAssetPaths.FishingAssetsRoot!;
    private static string LabVideosRoot => TestAssetPaths.FishingLabVideosRoot!;

    private static string ResolveLabVideo(string prefix)
    {
        var match = Directory.GetFiles(LabVideosRoot, $"{prefix}_*.mp4")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        Assert.False(string.IsNullOrEmpty(match), $"Lab video #{prefix} not found in {LabVideosRoot}");
        return match!;
    }

    private static List<ShadowResult> ScanShadowWindow(
        FishingShadowDetector detector,
        string videoPath,
        double startSec,
        double endSec,
        double sampleFps,
        out double avgMs)
    {
        Assert.True(File.Exists(videoPath), $"Video not found: {videoPath}");
        var results = new List<ShadowResult>();
        using var cap = new VideoCapture(videoPath);
        Assert.True(cap.IsOpened(), $"Failed to open video: {videoPath}");

        double fps = cap.Fps > 1.0 ? cap.Fps : 30.0;
        int totalFrames = (int)cap.FrameCount;
        int startFrame = Math.Max(0, (int)Math.Floor(startSec * fps));
        int endFrame = Math.Min(totalFrames, (int)Math.Ceiling(endSec * fps));
        double frameStep = Math.Max(1.0, fps / Math.Max(1.0, sampleFps));

        if (startFrame > 0)
            cap.Set(VideoCaptureProperties.PosFrames, startFrame);

        using var frame = new Mat();
        int curFrame = startFrame;
        double nextTarget = startFrame;
        var sw = new Stopwatch();
        while (curFrame < endFrame)
        {
            if (curFrame + 0.5 >= nextTarget)
            {
                if (!cap.Read(frame) || frame.Empty())
                    break;
                sw.Start();
                var res = detector.Detect(frame);
                sw.Stop();
                results.Add(res);
                nextTarget += frameStep;
            }
            else
            {
                if (!cap.Grab())
                    break;
            }
            curFrame++;
        }

        avgMs = results.Count > 0 ? sw.Elapsed.TotalMilliseconds / results.Count : 0.0;
        return results;
    }

    [LocalAssetFact(TestAssetKeys.FishingAssetsRoot, TestAssetKeys.FishingLabVideosRoot)]
    [Trait("Category", "VideoReplay")]
    public void Video_FishShadowsAndRareGolden_MultiWeatherRegression()
    {
        using var detector = new FishingShadowDetector(preferGolden: true);

        var cases = new (string Path, double T0, double T1, double Fps, ShadowType Expected)[]
        {
            (Path.Combine(FishingAssetsRoot, "fishing_五条鱼.mp4"), 1.0, 4.5, 5.0, ShadowType.FiveFishSchool),
            (Path.Combine(FishingAssetsRoot, "fishing_金色鱼影.mp4"), 1.0, 4.5, 5.0, ShadowType.GoldenShadow),
            (ResolveLabVideo("16"), 3.2, 5.5, 5.0, ShadowType.GoldenShadow),
            (ResolveLabVideo("44"), 20.0, 26.0, 5.0, ShadowType.GoldenShadow),
            (ResolveLabVideo("64"), 2.5, 4.8, 6.0, ShadowType.FiveFishSchool),
            (ResolveLabVideo("82"), 4.9, 5.6, 12.0, ShadowType.GoldenShadow),
            (ResolveLabVideo("85"), 0.5, 2.2, 8.0, ShadowType.FiveFishSchool),
        };

        foreach (var (vpath, t0, t1, fps, expected) in cases)
        {
            var results = ScanShadowWindow(detector, vpath, t0, t1, fps, out double avgMs);
            int hits = results.Count(r => r.ShadowType == expected);
            output.WriteLine($"Shadow {Path.GetFileName(vpath)} [{t0}..{t1}s]: expected={expected}, hits={hits}/{results.Count}, avg={avgMs:0.00}ms/frame");
            Assert.True(hits > 0, $"Expected {expected} in {Path.GetFileName(vpath)} [{t0}..{t1}s], observed: {string.Join(",", results.Select(r => r.ShadowType).Distinct())}");
        }
    }

    [LocalAssetFact(TestAssetKeys.FishingAssetsRoot)]
    [Trait("Category", "VideoReplay")]
    public void Video_PipelineWithShadowEnabled_IntegratesCleanly()
    {
        using var pipeline = new FishingPerceptionPipeline(enableLineRegionLock: true, preferGoldenShadow: true);
        string goldenPath = Path.Combine(FishingAssetsRoot, "fishing_金色鱼影.mp4");
        using var cap = new VideoCapture(goldenPath);
        Assert.True(cap.IsOpened());

        double fps = cap.Fps > 1.0 ? cap.Fps : 30.0;
        cap.Set(VideoCaptureProperties.PosFrames, (int)(1.0 * fps));
        using var frame = new Mat();
        int goldenFrames = 0;
        for (int i = 0; i < (int)(3.5 * fps); i++)
        {
            if (!cap.Read(frame) || frame.Empty()) break;
            if (i % 6 != 0) continue;
            var obs = pipeline.Analyze(frame, nowMs: i * 33, detectShadow: true);
            if (obs.SafeShadow.ShadowType == ShadowType.GoldenShadow)
                goldenFrames++;
        }

        output.WriteLine($"Pipeline+Shadow on fishing_金色鱼影.mp4: goldenFrames={goldenFrames}");
        Assert.True(goldenFrames > 0);
    }
}
