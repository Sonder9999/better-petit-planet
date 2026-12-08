using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public class CollectibleOcrTrackerTest
{
    private static readonly Rect Slot0Rect = new(80, 600, 100, 30);
    private static readonly Rect Slot1Rect = new(80, 675, 100, 30);

    private sealed class TagBasedRecognizer : ICollectibleTextRecognizer
    {
        private readonly Dictionary<byte, string> _tagToText = new();
        public int CallCount { get; private set; }
        public bool IsAvailable => true;

        public void SetTag(byte tag, string text) => _tagToText[tag] = text;

        public Task<string?> RecognizeAsync(Mat textImage, CancellationToken cancellationToken = default)
        {
            CallCount++;
            byte tag = textImage.At<Vec3b>(0, 0).Item0;
            return Task.FromResult<string?>(_tagToText.TryGetValue(tag, out string? text) ? text : string.Empty);
        }
    }

    private static Mat CreateFrame(byte slot0Tag = 0, byte slot1Tag = 0, Rect? slot0Rect = null, Rect? slot1Rect = null)
    {
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        if (slot0Tag != 0)
            Cv2.Rectangle(frame, slot0Rect ?? Slot0Rect, new Scalar(slot0Tag, 0, 0), -1);
        if (slot1Tag != 0)
            Cv2.Rectangle(frame, slot1Rect ?? Slot1Rect, new Scalar(slot1Tag, 0, 0), -1);
        return frame;
    }

    private static CollectiblePopupResult MakePopup(bool has0, bool has1, Rect? rect0 = null, Rect? rect1 = null)
    {
        var s0 = new CollectiblePopupSlotResult(0, has0, has0 ? 0.55 : 0.1, has0 ? 900 : 0, has0 ? (rect0 ?? Slot0Rect) : default);
        var s1 = new CollectiblePopupSlotResult(1, has1, has1 ? 0.55 : 0.1, has1 ? 900 : 0, has1 ? (rect1 ?? Slot1Rect) : default);
        return new CollectiblePopupResult(
            has0 || has1,
            has0 || has1 ? 0.55 : 0.1,
            (has0 ? 900 : 0) + (has1 ? 900 : 0),
            has0 ? s0.TextRect : s1.TextRect,
            new[] { s0, s1 });
    }

    private static async Task ObserveAndFlushAsync(
        CollectibleTracker tracker,
        Mat frame,
        CollectiblePopupResult popup,
        long nowMs)
    {
        tracker.ObserveNonBlocking(frame, popup, nowMs, CancellationToken.None);
        await tracker.WaitForPendingRecognitionsAsync();
    }

    [Fact]
    public void Normalizer_LoadsDefaultAssetJsonAndAppliesTypoMappings()
    {
        Assert.Equal("碎木", CollectibleOcrNormalizer.Normalize("碎朩"));
        Assert.Equal("杉木", CollectibleOcrNormalizer.Normalize("杉 朩"));
        Assert.Equal("步甲虫", CollectibleOcrNormalizer.Normalize("步 印 虫"));
        Assert.Equal("茴香凤蝶", CollectibleOcrNormalizer.Normalize("茴香 凤蝶"));
        Assert.Equal(string.Empty, CollectibleOcrNormalizer.Normalize("   "));
    }

    [Fact]
    public void CorrectionMap_LoadsAndMergesOverrideJsonFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bpp_ocr_map_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string baseFile = Path.Combine(tempDir, "base.json");
            string overrideFile = Path.Combine(tempDir, "override.json");
            File.WriteAllText(baseFile, """{"charReplacements":{"朩":"木"},"exactReplacements":{"步印虫":"步甲虫"}}""");
            File.WriteAllText(overrideFile, """{"exactReplacements":{"窟圭色":"测试鱼"}}""");

            var map = CollectibleOcrCorrectionMap.LoadFromFiles(baseFile, overrideFile);
            Assert.Equal("碎木", map.Normalize("碎朩"));
            Assert.Equal("步甲虫", map.Normalize("步印虫"));
            Assert.Equal("测试鱼", map.Normalize("窟圭色"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LongPressBatch_ThreeSameNameItems_CountsAllThree()
    {
        var ocr = new TagBasedRecognizer();
        ocr.SetTag(1, "碎木");
        ocr.SetTag(2, "碎木");
        ocr.SetTag(3, "碎木");
        var tracker = new CollectibleTracker(ocr);

        using var batch1 = CreateFrame(slot0Tag: 1, slot1Tag: 2);
        await ObserveAndFlushAsync(tracker, batch1, MakePopup(true, true), 1000);
        await ObserveAndFlushAsync(tracker, batch1, MakePopup(true, true), 1200);
        Assert.Equal(2, tracker.TotalCount);
        Assert.Equal(1, tracker.UniqueCount);

        // Both rows clear together for 200ms (> PopupGapMs=150ms), then 3rd item appears in slot 0.
        using var empty = CreateFrame();
        await ObserveAndFlushAsync(tracker, empty, MakePopup(false, false), 1400);
        await ObserveAndFlushAsync(tracker, empty, MakePopup(false, false), 1500);

        using var batch2 = CreateFrame(slot0Tag: 3);
        await ObserveAndFlushAsync(tracker, batch2, MakePopup(true, false), 1650);
        await ObserveAndFlushAsync(tracker, batch2, MakePopup(true, false), 1850);

        Assert.Equal(3, tracker.TotalCount);
        Assert.Equal(1, tracker.UniqueCount);
    }

    [Fact]
    public async Task OneByOnePickup_DifferentItems_ShiftUpAfterSlot1Counted_DoesNotDoubleCount()
    {
        var ocr = new TagBasedRecognizer();
        ocr.SetTag(1, "碎木");
        ocr.SetTag(2, "杉木");
        var tracker = new CollectibleTracker(ocr);

        using var onlySlot0 = CreateFrame(slot0Tag: 1);
        await ObserveAndFlushAsync(tracker, onlySlot0, MakePopup(true, false), 1000);
        await ObserveAndFlushAsync(tracker, onlySlot0, MakePopup(true, false), 1200);
        Assert.Equal(1, tracker.TotalCount);

        using var both = CreateFrame(slot0Tag: 1, slot1Tag: 2);
        await ObserveAndFlushAsync(tracker, both, MakePopup(true, true), 1400);
        await ObserveAndFlushAsync(tracker, both, MakePopup(true, true), 1600);
        Assert.Equal(2, tracker.TotalCount);

        using var promoted = CreateFrame(slot0Tag: 2);
        for (long t = 1800; t <= 3400; t += 200)
            await ObserveAndFlushAsync(tracker, promoted, MakePopup(true, false), t);

        Assert.Equal(2, tracker.TotalCount);
        Assert.Equal(new[] { "碎木", "杉木" }, tracker.Entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public async Task OneByOnePickup_ShiftUpBeforeSlot1Counted_CountsOnceInSlot0()
    {
        var ocr = new TagBasedRecognizer();
        ocr.SetTag(1, "碎木");
        ocr.SetTag(2, "杉木");
        var tracker = new CollectibleTracker(ocr);

        using var onlySlot0 = CreateFrame(slot0Tag: 1);
        await ObserveAndFlushAsync(tracker, onlySlot0, MakePopup(true, false), 1000);
        await ObserveAndFlushAsync(tracker, onlySlot0, MakePopup(true, false), 1200);
        Assert.Equal(1, tracker.TotalCount);

        using var both = CreateFrame(slot0Tag: 1, slot1Tag: 2);
        await ObserveAndFlushAsync(tracker, both, MakePopup(true, true), 1400);
        Assert.Equal(1, tracker.TotalCount);

        using var promoted = CreateFrame(slot0Tag: 2);
        await ObserveAndFlushAsync(tracker, promoted, MakePopup(true, false), 1600);
        await ObserveAndFlushAsync(tracker, promoted, MakePopup(true, false), 1800);
        await ObserveAndFlushAsync(tracker, promoted, MakePopup(true, false), 2800);

        Assert.Equal(2, tracker.TotalCount);
        Assert.Equal(new[] { "碎木", "杉木" }, tracker.Entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public async Task OneByOnePickup_SameNameItems_ShiftUp_CountsExactlyTwo()
    {
        var ocr = new TagBasedRecognizer();
        ocr.SetTag(1, "碎木");
        ocr.SetTag(2, "碎木");
        var tracker = new CollectibleTracker(ocr);

        using var onlySlot0 = CreateFrame(slot0Tag: 1);
        await ObserveAndFlushAsync(tracker, onlySlot0, MakePopup(true, false), 1000);
        await ObserveAndFlushAsync(tracker, onlySlot0, MakePopup(true, false), 1200);
        Assert.Equal(1, tracker.TotalCount);

        using var both = CreateFrame(slot0Tag: 1, slot1Tag: 2);
        await ObserveAndFlushAsync(tracker, both, MakePopup(true, true), 1400);
        await ObserveAndFlushAsync(tracker, both, MakePopup(true, true), 1600);
        Assert.Equal(2, tracker.TotalCount);

        using var promoted = CreateFrame(slot0Tag: 2);
        for (long t = 1800; t <= 3200; t += 200)
            await ObserveAndFlushAsync(tracker, promoted, MakePopup(true, false), t);

        Assert.Equal(2, tracker.TotalCount);
        Assert.Equal(1, tracker.UniqueCount);
    }

    [Fact]
    public async Task SamePopup_TypoFlickerAfterCounted_DoesNotDoubleCount()
    {
        var ocr = new TagBasedRecognizer();
        ocr.SetTag(1, "碎朩");
        var tracker = new CollectibleTracker(ocr);

        using var frame = CreateFrame(slot0Tag: 1);
        await ObserveAndFlushAsync(tracker, frame, MakePopup(true, false), 1000);
        await ObserveAndFlushAsync(tracker, frame, MakePopup(true, false), 1200);
        Assert.Equal(1, tracker.TotalCount);
        Assert.Equal("碎木", tracker.LastRecognizedName);

        ocr.SetTag(1, "碎木");
        await ObserveAndFlushAsync(tracker, frame, MakePopup(true, false), 2200);
        await ObserveAndFlushAsync(tracker, frame, MakePopup(true, false), 2400);
        Assert.Equal(1, tracker.TotalCount);
        Assert.Equal(1, tracker.UniqueCount);
    }

    [Fact]
    public async Task SlidingAnimation_SkipsOcrWhileTextRectMoving_CountsOnceSettled()
    {
        var ocr = new TagBasedRecognizer();
        ocr.SetTag(1, "碎木");
        var tracker = new CollectibleTracker(ocr);

        var rectA = new Rect(60, 600, 100, 30);
        var rectB = new Rect(80, 600, 100, 30);
        var rectC = new Rect(100, 600, 100, 30);

        using var fA = CreateFrame(slot0Tag: 1, slot0Rect: rectA);
        using var fB = CreateFrame(slot0Tag: 1, slot0Rect: rectB);
        using var fC = CreateFrame(slot0Tag: 1, slot0Rect: rectC);

        await ObserveAndFlushAsync(tracker, fA, MakePopup(true, false, rect0: rectA), 1000);
        int callsAfterFirst = ocr.CallCount;
        await ObserveAndFlushAsync(tracker, fB, MakePopup(true, false, rect0: rectB), 1200);
        Assert.Equal(callsAfterFirst, ocr.CallCount);
        await ObserveAndFlushAsync(tracker, fC, MakePopup(true, false, rect0: rectC), 1400);
        Assert.Equal(callsAfterFirst, ocr.CallCount);

        await ObserveAndFlushAsync(tracker, fC, MakePopup(true, false, rect0: rectC), 1600);
        Assert.Equal(1, tracker.TotalCount);
    }
}
