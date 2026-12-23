using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class RescueReplayTest(ITestOutputHelper output)
{

    private sealed class RecordingInput : INavInput
    {
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport { get; } = new(0, 0, 2560, 1440, 144, 1);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public List<KeyMask> Holds { get; } = [];
        public List<Uv> Clicks { get; } = [];
        public List<(Uv Target, int Detents)> Scrolls { get; } = [];

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
            ValueTask.FromResult<IAsyncDisposable>(new NoopDispose());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) { Holds.Add(keys); return Task.CompletedTask; }
        public Task ClickAsync(Uv target, CancellationToken ct) { Clicks.Add(target); return Task.CompletedTask; }
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) { Scrolls.Add((target, detents)); return Task.CompletedTask; }
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => Task.FromResult(0);
        public Task ReleaseAsync() => Task.CompletedTask;
        private sealed class NoopDispose : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class SyntheticFrames(params Mat[] frames) : ICaptureFrameSource
    {
        private int _index;

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            var frame = frames[_index++];
            var viewport = new NormalizedViewport(0, 0, frame.Width, frame.Height, 96, 1);
            return ValueTask.FromResult<CapturedFrame?>(new(frame.Clone(), viewport, _index, _index, $"frame-{_index}"));
        }
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task SlowHudReturnRetriesEscOnlyOnVisiblePhone(bool stillOpen, int expectedEsc)
    {
        using var blank = new Mat(360, 640, MatType.CV_8UC3, Scalar.All(0));
        using var hud = blank.Clone();
        using var phone = blank.Clone();
        Cv2.Circle(hud, new Point(50, 340), 8, Scalar.All(255), -1);
        Cv2.Circle(phone, new Point(140, 308), 7, Scalar.All(255), -1);
        using var templates = new RescueDialogTemplates
        {
            ReferenceWidth = hud.Width, ReferenceHeight = hud.Height,
            HudTemplate = RescueDialogReader.CropGrayTemplate(hud, RescueDialogReader.HudRoi),
            PhoneBarTemplate = RescueDialogReader.CropGrayTemplate(phone, RescueDialogReader.PhoneTemplateRoi)
        };
        var input = new RecordingInput();
        // Missing icon closes the phone. Simulate a slow transition after the first Esc.
        var frames = new SyntheticFrames(hud, hud, phone, phone, blank, stillOpen ? phone : blank, hud, hud);
        long now = 0;
        var service = new UnstuckService(input, frames, new RescueDialogReader(templates), TestMapMetadata(),
            timing: FastTiming() with { PollInterval = TimeSpan.FromSeconds(3) }, clockMs: () => now,
            delayAsync: (delay, _) => { now += (long)delay.TotalMilliseconds; return Task.CompletedTask; });
        var result = await service.UnstuckAsync(RescueIntent.Inspect, default);
        Assert.True(result.HudReady);
        Assert.Equal(expectedEsc, input.Holds.Count(k => k == KeyMask.Esc));
    }

    private static MapMetadata TestMapMetadata() => new(
        new MapKey("island-cn", "v1"),
        new GridSpec(208, 192, 0.6, 0.6, 0),
        null,
        new Anchor("entrance", new GridPoint(8, 7), 0, 0, 0, 0.45),
        ImmutableArray<Anchor>.Empty,
        SupportsMapUi: true,
        SupportsRescue: true);

    [Fact]
    public void TextClassifier_RejectsOptionConflict_AndMidTypewriterTruncation()
    {
        var conflict1 = RescueDialogReader.ClassifyText("被困住了，要呼叫络米星联的救援吗？", "返回入口", "取消");
        Assert.Equal(RescueText.Unknown, conflict1.Text);
        Assert.True(conflict1.OptionConflict);

        var conflict2 = RescueDialogReader.ClassifyText("这里无法直接呼叫救援，是否返回此处入口？", "呼叫救援", "取消");
        Assert.Equal(RescueText.Unknown, conflict2.Text);
        Assert.True(conflict2.OptionConflict);

        var coolingWithOpt = RescueDialogReader.ClassifyText("救援响应中，请稍后。", "呼叫救援", null);
        Assert.Equal(RescueText.Unknown, coolingWithOpt.Text);
        Assert.True(coolingWithOpt.OptionConflict);

        Assert.Equal(RescueText.Unknown, RescueDialogReader.ClassifyText("被困住了，要呼叫").Text);
        Assert.Equal(RescueText.Unknown, RescueDialogReader.ClassifyText("救援响").Text);
        Assert.Equal(RescueText.Unknown, RescueDialogReader.ClassifyText("成功抵").Text);
    }

    [Theory]
    [InlineData(0.330, 0.692)] // Bottom-right 4th column (previously clipped by Right=0.340)
    [InlineData(0.147, 0.300)] // Top-left 1st column (previously clipped by Top=0.550)
    [InlineData(0.330, 0.300)] // Top-right 4th column
    public void TryFindUnstuckIcon_LocatesIconAnywhereInPhoneGrid(double centerX, double centerY)
    {
        const int w = 640, h = 360;
        using var refFrame = new Mat(h, w, MatType.CV_8UC3, Scalar.All(20));
        // Draw distinctive phone footer bar and icon pattern in reference frame.
        Cv2.Rectangle(refFrame, new Rect(90, 302, 120, 14), new Scalar(220, 220, 220), -1);
        Cv2.Circle(refFrame, new Point(140, 308), 6, new Scalar(40, 40, 40), -1);
        DrawSyntheticUnstuckIcon(refFrame, 0.208, 0.692);

        using var templates = new RescueDialogTemplates
        {
            ReferenceWidth = w,
            ReferenceHeight = h,
            PhoneBarTemplate = RescueDialogReader.CropGrayTemplate(refFrame, RescueDialogReader.PhoneTemplateRoi),
            UnstuckIconTemplate = RescueDialogReader.CropGrayTemplate(refFrame, RescueDialogReader.UnstuckIconTemplateRoi)
        };

        using var testFrame = new Mat(h, w, MatType.CV_8UC3, Scalar.All(20));
        Cv2.Rectangle(testFrame, new Rect(90, 302, 120, 14), new Scalar(220, 220, 220), -1);
        Cv2.Circle(testFrame, new Point(140, 308), 6, new Scalar(40, 40, 40), -1);
        DrawSyntheticUnstuckIcon(testFrame, centerX, centerY);

        var reader = new RescueDialogReader(templates);
        Assert.True(reader.TryFindUnstuckIcon(testFrame, out var found, out double score));
        Assert.True(score > RescueDialogReader.UnstuckIconThreshold);
        Assert.InRange(found.X, centerX - 0.015, centerX + 0.015);
        Assert.InRange(found.Y, centerY - 0.020, centerY + 0.020);
    }

    [Theory]
    [InlineData(0)] // Visible before scrolling
    [InlineData(1)] // Visible after 1st scroll
    [InlineData(2)] // Visible after 2nd scroll
    public async Task UnstuckService_ScansBeforeScrollingAndRetriesScrolls(int scrollIndexWhereIconAppears)
    {
        const int w = 640, h = 360;
        using var blank = new Mat(h, w, MatType.CV_8UC3, Scalar.All(20));
        using var hud = blank.Clone();
        using var phoneWithoutIcon = blank.Clone();
        Cv2.Circle(hud, new Point(50, 340), 8, Scalar.All(255), -1);
        Cv2.Rectangle(phoneWithoutIcon, new Rect(90, 302, 120, 14), new Scalar(220, 220, 220), -1);
        Cv2.Circle(phoneWithoutIcon, new Point(140, 308), 6, new Scalar(40, 40, 40), -1);

        using var phoneRef = phoneWithoutIcon.Clone();
        DrawSyntheticUnstuckIcon(phoneRef, 0.208, 0.692);
        using var phoneWithRightColIcon = phoneWithoutIcon.Clone();
        DrawSyntheticUnstuckIcon(phoneWithRightColIcon, 0.330, 0.692);

        using var templates = new RescueDialogTemplates
        {
            ReferenceWidth = w,
            ReferenceHeight = h,
            HudTemplate = RescueDialogReader.CropGrayTemplate(hud, RescueDialogReader.HudRoi),
            PhoneBarTemplate = RescueDialogReader.CropGrayTemplate(phoneRef, RescueDialogReader.PhoneTemplateRoi),
            UnstuckIconTemplate = RescueDialogReader.CropGrayTemplate(phoneRef, RescueDialogReader.UnstuckIconTemplateRoi)
        };

        var seq = new List<Mat> { hud, hud, phoneWithoutIcon };
        for (int i = 0; i < scrollIndexWhereIconAppears; i++)
            seq.Add(phoneWithoutIcon);
        seq.Add(phoneWithRightColIcon);
        // After clicking icon, return cooling dialog via OCR -> click advance -> phone returns -> close to HUD.
        seq.Add(blank);
        seq.Add(phoneWithoutIcon);
        seq.Add(hud);
        seq.Add(hud);

        var input = new RecordingInput();
        var frames = new SyntheticFrames(seq.ToArray());
        var reader = new RescueDialogReader(templates, _ => "救援响应中，请稍后。");
        var service = new UnstuckService(input, frames, reader, TestMapMetadata(), timing: FastTiming());

        var result = await service.UnstuckAsync(RescueIntent.Inspect, default);
        Assert.Equal(RescueText.Cooling, result.Text);
        Assert.True(result.HudReady);
        Assert.Equal(scrollIndexWhereIconAppears, input.Scrolls.Count);
        Assert.NotEmpty(input.Clicks);
        Assert.InRange(input.Clicks[0].X, 0.315, 0.345);
        Assert.InRange(input.Clicks[0].Y, 0.672, 0.712);
    }

    [Fact]
    public void LocalValidationScreenshots_DetectPhoneBarAndUnstuckIcon()
    {
        string? dir = FindLocalValidationDir();
        if (dir is null) return;

        string[] images = Directory.GetFiles(dir, "*.png");
        if (images.Length == 0) return;

        using var templates = RescueDialogTemplates.LoadFromAssetDirectory();
        Assert.NotNull(templates);
        Assert.NotNull(templates!.UnstuckIconTemplate);

        var reader = new RescueDialogReader(templates);
        foreach (string path in images)
        {
            using var frame = Cv2.ImRead(path, ImreadModes.Color);
            Assert.False(frame.Empty(), $"Failed to read {path}");

            bool phoneOk = reader.TryFindPhoneBar(frame, out var barRect, out double phoneScore);
            bool iconOk = reader.TryFindUnstuckIcon(frame, out var iconCenter, out double iconScore);
            output.WriteLine($"{Path.GetFileName(path)} ({frame.Width}x{frame.Height}): phone={phoneOk} (score={phoneScore:F4}, rect=[{barRect.Left:F3},{barRect.Top:F3},{barRect.Right:F3},{barRect.Bottom:F3}]), unstuck={iconOk} (score={iconScore:F4}, center=({iconCenter.X:F3},{iconCenter.Y:F3}), px=({iconCenter.X * frame.Width:F0},{iconCenter.Y * frame.Height:F0}))");

            Assert.True(phoneOk, $"Phone bar not detected in {Path.GetFileName(path)} (score={phoneScore:F4})");
            Assert.True(iconOk, $"Unstuck icon not detected in {Path.GetFileName(path)} (score={iconScore:F4})");
        }
    }

    private static string? FindLocalValidationDir()
    {
        string? cursor = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(cursor); i++)
        {
            string candidate = Path.Combine(cursor, "Validation", "navigation-v2", "unstuck");
            if (Directory.Exists(candidate)) return candidate;
            string fromRoot = Path.Combine(cursor, "Test", "BetterPetitPlanet.Test", "Validation", "navigation-v2", "unstuck");
            if (Directory.Exists(fromRoot)) return fromRoot;
            cursor = Directory.GetParent(cursor)?.FullName;
        }
        return null;
    }

    private static void DrawSyntheticUnstuckIcon(Mat frame, double centerX, double centerY)
    {
        int cx = (int)Math.Round(centerX * frame.Width);
        int cy = (int)Math.Round(centerY * frame.Height);
        Cv2.Rectangle(frame, new Rect(cx - 12, cy - 12, 24, 24), new Scalar(120, 210, 120), -1);
        Cv2.Circle(frame, new Point(cx - 3, cy - 3), 4, new Scalar(255, 255, 255), -1);
        Cv2.Line(frame, new Point(cx - 8, cy + 7), new Point(cx + 8, cy - 7), new Scalar(30, 30, 30), 2);
    }

    private static UnstuckTimingOptions FastTiming() => new()
    {
        KeyHold = TimeSpan.Zero,
        PollInterval = TimeSpan.Zero,
        PhoneOpenWait = TimeSpan.Zero,
        PhoneScrollSpacing = TimeSpan.Zero,
        PhoneScrollSettle = TimeSpan.Zero,
        DialogTypingWait = TimeSpan.Zero,
        OptionAppearWait = TimeSpan.Zero,
        DialogueAdvanceWait = TimeSpan.Zero
    };
}
