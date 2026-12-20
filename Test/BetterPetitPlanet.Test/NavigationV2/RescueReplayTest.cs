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

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class RescueReplayTest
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
