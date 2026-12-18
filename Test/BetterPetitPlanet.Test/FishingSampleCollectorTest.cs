using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class FishingSampleCollectorTest
{
    private static YoloDetection MakeDet(int classId, string key, float conf, double nx = 0.40, double ny = 0.35, double nw = 0.08, double nh = 0.10) =>
        new(
            YoloModelKind.Fishing,
            classId,
            key,
            key,
            conf,
            (float)(nx * 1920),
            (float)(ny * 1080),
            (float)((nx + nw) * 1920),
            (float)((ny + nh) * 1080),
            nx,
            ny,
            nw,
            nh,
            "#34D399");

    [Fact]
    public void HasHardLowConfidenceFish_MatchesOnlyFishClassesInWindow()
    {
        Assert.False(FishingSampleCollector.HasHardLowConfidenceFish(Array.Empty<YoloDetection>()));
        Assert.False(FishingSampleCollector.HasHardLowConfidenceFish(new[] { MakeDet(0, "single_shadow", 0.42f) }));
        Assert.False(FishingSampleCollector.HasHardLowConfidenceFish(new[] { MakeDet(4, "aim_ring_solid", 0.22f) }));
        Assert.False(FishingSampleCollector.HasHardLowConfidenceFish(new[] { MakeDet(3, "bobber", 0.20f) }));
        Assert.True(FishingSampleCollector.HasHardLowConfidenceFish(new[] { MakeDet(0, "single_shadow", 0.24f) }));
        Assert.True(FishingSampleCollector.HasHardLowConfidenceFish(new[] { MakeDet(1, "five_school", 0.15f) }));
        Assert.True(FishingSampleCollector.HasHardLowConfidenceFish(new[] { MakeDet(2, "golden_shadow", 0.35f) }));
    }

    [Fact]
    public void EstimateLighting_ClassifiesNightDayAndGlare()
    {
        using var night = new Mat(180, 320, MatType.CV_8UC3, new Scalar(30, 35, 40));
        var (_, _, pNight) = FishingSampleCollector.EstimateLighting(night);
        Assert.Equal("night", pNight);

        using var day = new Mat(180, 320, MatType.CV_8UC3, new Scalar(130, 130, 130));
        var (_, _, pDay) = FishingSampleCollector.EstimateLighting(day);
        Assert.Equal("day", pDay);

        using var glare = new Mat(180, 320, MatType.CV_8UC3, new Scalar(235, 235, 235));
        var (_, brightRatio, pGlare) = FishingSampleCollector.EstimateLighting(glare);
        Assert.Equal("day_glare", pGlare);
        Assert.True(brightRatio > 0.9);
    }

    [Fact]
    public async Task Collector_WritesSortedBucketsMetadataAndRespectsCooldown()
    {
        string tempRoot = Path.Combine(AppContext.BaseDirectory, "_test_fish_samples_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var collector = new FishingSampleCollector(
                rootDirectory: tempRoot,
                enabled: true,
                queueCapacity: 16,
                jpegQuality: 90,
                hardLowConfCooldownMs: 5000);

            using var frame = new Mat(270, 480, MatType.CV_8UC3, new Scalar(140, 120, 60));
            var ctx = new FishingSampleContext("island_test", 137.25, 166.5, 0, 180.0, 180.0, "move_scan");
            var highDet = new List<YoloDetection> { MakeDet(0, "single_shadow", 0.62f) };
            var lowDet = new List<YoloDetection> { MakeDet(0, "single_shadow", 0.23f) };

            Assert.True(collector.TryEnqueue(FishingSampleBucket.PosCaught, "hooked_caught", frame, highDet, "YOLO(Dml)", AimRingState.SolidLocked, ctx));
            Assert.True(collector.TryEnqueue(FishingSampleBucket.NegWaitTimeout, "wait_bite_timeout", frame, highDet, "YOLO(Dml)", AimRingState.SolidLocked, ctx));
            Assert.True(collector.TryEnqueue(FishingSampleBucket.NegCancelOor, "aim_cancel_oor", frame, highDet, "YOLO(Dml)", AimRingState.DashedNotLocked, ctx));

            Assert.True(collector.TryEnqueueHardLowConf(frame, lowDet, "YOLO(Dml)", AimRingState.None, ctx, nowTickMs: 10000));
            Assert.False(collector.TryEnqueueHardLowConf(frame, lowDet, "YOLO(Dml)", AimRingState.None, ctx, nowTickMs: 12000));
            Assert.True(collector.TryEnqueueHardLowConf(frame, lowDet, "YOLO(Dml)", AimRingState.None, ctx, nowTickMs: 16000));

            Assert.False(collector.TryEnqueueEmptyWater(frame, highDet, "YOLO(Dml)", AimRingState.None, ctx, nowTickMs: 10000));
            Assert.True(collector.TryEnqueueEmptyWater(frame, Array.Empty<YoloDetection>(), "YOLO(Dml)", AimRingState.None, ctx, nowTickMs: 10000));
            Assert.False(collector.TryEnqueueEmptyWater(frame, Array.Empty<YoloDetection>(), "YOLO(Dml)", AimRingState.None, ctx, nowTickMs: 25000));
            Assert.True(collector.TryEnqueueEmptyWater(frame, new[] { MakeDet(3, "bobber", 0.50f) }, "YOLO(Dml)", AimRingState.None, ctx, nowTickMs: 41000));

            Assert.True(await collector.FlushAsync(TimeSpan.FromSeconds(5)));

            var stats = collector.GetStats();
            Assert.Equal(1, stats.PosCaught);
            Assert.Equal(1, stats.NegWaitTimeout);
            Assert.Equal(1, stats.NegCancelOor);
            Assert.Equal(2, stats.HardLowConf);
            Assert.Equal(2, stats.NegEmptyWater);
            Assert.Equal(0, stats.Dropped);
            Assert.Equal(0, stats.Failed);

            string emptyDir = Path.Combine(tempRoot, "neg_empty_water");
            Assert.Equal(2, Directory.GetFiles(emptyDir, "*.jpg").Length);
            Assert.Equal(2, Directory.GetFiles(emptyDir, "*.json").Length);

            string posDir = Path.Combine(tempRoot, "pos_caught");
            string[] jpgs = Directory.GetFiles(posDir, "*.jpg");
            string[] jsons = Directory.GetFiles(posDir, "*.json");
            Assert.Single(jpgs);
            Assert.Single(jsons);

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsons[0]));
            var root = doc.RootElement;
            Assert.Equal("pos_caught", root.GetProperty("bucket").GetString());
            Assert.Equal("hooked_caught", root.GetProperty("reason").GetString());
            Assert.Equal("move_scan", root.GetProperty("source").GetString());
            Assert.Equal("island_test", root.GetProperty("map").GetString());
            Assert.Equal(1, root.GetProperty("detections").GetArrayLength());
            Assert.Equal(1, root.GetProperty("yoloLines").GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
