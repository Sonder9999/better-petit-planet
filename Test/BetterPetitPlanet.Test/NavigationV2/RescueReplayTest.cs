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

using static BetterPetitPlanet.Test.NavigationV2.NavigationTestData;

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

    private sealed class SequenceFrameSource(params string[] fileNames) : ICaptureFrameSource
    {
        private readonly Queue<string> _queue = new(fileNames);
        private string? _last;
        private int _index;

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            string name = _queue.Count > 0 ? _queue.Dequeue() : _last!;
            _last = name;
            string path = Path.Combine(Phase01Dir, name);
            var mat = Cv2.ImRead(path, ImreadModes.Color);
            Assert.False(mat.Empty(), $"Missing Phase 0.1 evidence image: {path}");
            var vp = new NormalizedViewport(0, 0, mat.Width, mat.Height, 144, 1);
            return ValueTask.FromResult<CapturedFrame?>(new CapturedFrame(mat, vp, _index * 100L, _index * 100L + 10, $"{name}#{_index++}"));
        }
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

    private static RescueDialogTemplates LoadRealTemplates()
    {
        Assert.True(Directory.Exists(Phase01Dir), $"Missing Phase 0.1 evidence directory: {Phase01Dir}");
        using var initial = LoadPng("initial.png");
        using var phone = LoadPng("phone.png");
        using var bottom = LoadPng("bottom.png");
        using var qNearby = LoadPng("question.png");
        using var cNearby = LoadPng("choose1.png");
        using var qEntrance = LoadPng("two_question.png");
        using var cEntrance = LoadPng("two_choose.png");
        using var qCooling = LoadPng("cd0_question.png");

        return new RescueDialogTemplates
        {
            HudTemplate = RescueDialogReader.CropGrayTemplate(initial, RescueDialogReader.HudRoi),
            PhoneBarTemplate = RescueDialogReader.CropGrayTemplate(phone, RescueDialogReader.PhoneTemplateRoi),
            UnstuckIconTemplate = RescueDialogReader.CropGrayTemplate(bottom, RescueDialogReader.UnstuckIconTemplateRoi),
            NearbyBodyTemplate = RescueDialogReader.CropGrayTemplate(qNearby, RescueDialogReader.DialogTextRoi),
            EntranceBodyTemplate = RescueDialogReader.CropGrayTemplate(qEntrance, RescueDialogReader.DialogTextRoi),
            CoolingBodyTemplate = RescueDialogReader.CropGrayTemplate(qCooling, RescueDialogReader.DialogTextRoi),
            ConfirmNearbyOptionTemplate = RescueDialogReader.CropGrayTemplate(cNearby, RescueDialogReader.ConfirmOptionRoi),
            ConfirmEntranceOptionTemplate = RescueDialogReader.CropGrayTemplate(cEntrance, RescueDialogReader.ConfirmOptionRoi),
            CancelOptionTemplate = RescueDialogReader.CropGrayTemplate(cNearby, RescueDialogReader.CancelOptionRoi)
        };
    }

    private static Mat LoadPng(string name)
    {
        string path = Path.Combine(Phase01Dir, name);
        Assert.True(File.Exists(path), $"Missing Phase 0.1 screenshot: {path}");
        var mat = Cv2.ImRead(path, ImreadModes.Color);
        Assert.False(mat.Empty(), $"Unreadable PNG: {path}");
        return mat;
    }

    private static MapMetadata TestMapMetadata() => new(
        new MapKey("island-cn", "v1"),
        new GridSpec(208, 192, 0.6, 0.6, 0),
        null,
        new Anchor("entrance", new GridPoint(8, 7), 0, 0, 0, 0.45),
        ImmutableArray<Anchor>.Empty,
        SupportsMapUi: true,
        SupportsRescue: true);

    [ReplayFact(nameof(Phase01Dir))]
    public void RealPhase01Screenshots_ClassifyAllFourStates_AndMatchYellowIcon()
    {
        using var templates = LoadRealTemplates();
        var reader = new RescueDialogReader(templates);

        // HUD & Phone verification on real captures.
        using (var oneHud = LoadPng("one_hud.png")) Assert.True(reader.IsHudVisible(oneHud, out _));
        using (var twoHud = LoadPng("two_hud.png")) Assert.True(reader.IsHudVisible(twoHud, out _));
        using (var phone2 = LoadPng("phone2.png")) Assert.True(reader.IsPhoneVisible(phone2, out _));
        using (var cd0Phone = LoadPng("cd0_phone.png")) Assert.True(reader.IsPhoneVisible(cd0Phone, out _));

        // Yellow unstuck icon stays >0.88 even during cooldown (must NOT infer cooldown from icon color).
        foreach (string bottomFile in new[] { "bottom.png", "second_bottom.png", "cd0_bottom.png", "cd1_bottom.png", "cd2_bottom.png" })
        {
            using var img = LoadPng(bottomFile);
            Assert.True(reader.TryFindUnstuckIcon(img, out var center, out double score), $"{bottomFile}: score={score}");
            Assert.True(score > RescueDialogReader.UnstuckIconThreshold);
            Assert.InRange(center.X, 0.18, 0.22);
            Assert.InRange(center.Y, 0.67, 0.72);
        }

        // Four-state dialog classification on real screenshots.
        using (var nearbyQ = LoadPng("question.png")) Assert.Equal(RescueText.Nearby, reader.Read(nearbyQ).Text);
        using (var nearbyOpt = LoadPng("choose1.png"))
        {
            var obs = reader.Read(nearbyOpt);
            Assert.Equal(RescueText.Nearby, obs.Text);
            Assert.True(obs.HasConfirmOption);
            Assert.True(obs.HasCancelOption);
        }
        using (var entranceQ = LoadPng("two_question.png")) Assert.Equal(RescueText.Entrance, reader.Read(entranceQ).Text);
        using (var entranceOpt = LoadPng("two_choose.png"))
        {
            var obs = reader.Read(entranceOpt);
            Assert.Equal(RescueText.Entrance, obs.Text);
            Assert.True(obs.HasConfirmOption);
            Assert.True(obs.HasCancelOption);
        }
        using (var cd0 = LoadPng("cd0_question.png"))
        {
            var obs = reader.Read(cd0);
            Assert.Equal(RescueText.Cooling, obs.Text);
            Assert.False(obs.HasConfirmOption);
            Assert.False(obs.HasCancelOption);
        }
        using (var cd1 = LoadPng("cd1_question.png")) Assert.Equal(RescueText.Cooling, reader.Read(cd1).Text);
        using (var cd2 = LoadPng("cd2_choose.png"))
        {
            var obs = reader.Read(cd2);
            Assert.Equal(RescueText.Nearby, obs.Text);
            Assert.True(obs.HasConfirmOption);
        }
        using (var hud = LoadPng("initial.png")) Assert.Equal(RescueText.Unknown, reader.Read(hud).Text);
    }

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

    [ReplayFact(nameof(Phase01Dir))]
    public async Task UnstuckService_InspectAndIntentMismatch_ClickCancelAndNeverConfirm()
    {
        using var templates = LoadRealTemplates();
        var reader = new RescueDialogReader(templates);
        var input = new RecordingInput();
        var frames = new SequenceFrameSource(
            "initial.png", "initial.png",     // 2x HUD
            "phone.png",                      // phone open
            "bottom.png",                     // scrolled icon
            "question.png",                   // Nearby body
            "choose1.png",                    // Nearby options
            "phone.png",                      // back to phone after cancel
            "initial.png", "initial.png");    // 2x HUD after Esc

        var service = new UnstuckService(input, frames, reader, TestMapMetadata(),
            timing: FastTiming(), delayAsync: (_, _) => Task.CompletedTask);

        // ReturnToEntrance on a Nearby dialog must NEVER click Confirm (0.722, 0.523).
        var res = await service.UnstuckAsync(RescueIntent.ReturnToEntrance, CancellationToken.None);
        Assert.Equal(RescueText.Nearby, res.Text);
        Assert.False(res.Confirmed);
        Assert.True(res.HudReady);
        Assert.False(res.PositionInvalidated);
        Assert.DoesNotContain(RescueDialogReader.ConfirmClickPoint, input.Clicks);
        Assert.Contains(RescueDialogReader.CancelClickPoint, input.Clicks);
        Assert.Equal(2, input.Holds.Count(k => k == KeyMask.Esc));
        Assert.Single(input.Scrolls);
        Assert.Equal((RescueDialogReader.PhoneListScrollPoint, -8), input.Scrolls[0]);
    }

    [ReplayFact(nameof(Phase01Dir))]
    public async Task UnstuckService_NearbyReturnsViaPhoneEsc_EntranceReturnsDirectlyToHud()
    {
        using var templates = LoadRealTemplates();
        var reader = new RescueDialogReader(templates);

        // 1. Nearby rescue (NorthOnly) -> confirms, waits through phone, closes with Esc, 2x HUD.
        var input1 = new RecordingInput();
        var frames1 = new SequenceFrameSource(
            "initial.png", "initial.png",
            "phone.png", "bottom.png",
            "question.png", "choose1.png",
            "phone2.png",
            "one_hud.png", "one_hud.png");
        var svc1 = new UnstuckService(input1, frames1, reader, TestMapMetadata(), timing: FastTiming(), delayAsync: (_, _) => Task.CompletedTask);
        var r1 = await svc1.UnstuckAsync(RescueIntent.NorthOnly, CancellationToken.None);

        Assert.Equal(RescueText.Nearby, r1.Text);
        Assert.True(r1.Confirmed);
        Assert.True(r1.HudReady);
        Assert.True(r1.PositionInvalidated);
        Assert.Null(r1.ExpectedAnchor);
        Assert.Contains(RescueDialogReader.ConfirmClickPoint, input1.Clicks);
        Assert.Equal(2, input1.Holds.Count(k => k == KeyMask.Esc)); // Open phone + close phone after rescue.

        // 2. Entrance rescue -> confirms, waits directly through loading to 2x HUD WITHOUT extra Esc.
        var input2 = new RecordingInput();
        var frames2 = new SequenceFrameSource(
            "one_hud.png", "one_hud.png",
            "two_phone.png", "second_bottom.png",
            "two_question.png", "two_choose.png",
            "two_hud.png", "two_hud.png");
        var svc2 = new UnstuckService(input2, frames2, reader, TestMapMetadata(), timing: FastTiming(), delayAsync: (_, _) => Task.CompletedTask);
        var r2 = await svc2.UnstuckAsync(RescueIntent.ReturnToEntrance, CancellationToken.None);

        Assert.Equal(RescueText.Entrance, r2.Text);
        Assert.True(r2.Confirmed);
        Assert.True(r2.HudReady);
        Assert.True(r2.PositionInvalidated);
        Assert.NotNull(r2.ExpectedAnchor);
        Assert.Equal(TestMapMetadata().Entrance, r2.ExpectedAnchor);
        Assert.Equal(1, input2.Holds.Count(k => k == KeyMask.Esc)); // Only the initial Esc to open phone!
    }

    [ReplayFact(nameof(Phase01Dir))]
    public async Task UnstuckService_CoolingDismissesCleanlyWithoutConfirm()
    {
        using var templates = LoadRealTemplates();
        var reader = new RescueDialogReader(templates);
        var input = new RecordingInput();
        var frames = new SequenceFrameSource(
            "two_hud.png", "two_hud.png",
            "cd0_phone.png", "cd0_bottom.png",
            "cd0_question.png",
            "cd0_phone.png",
            "two_hud.png", "two_hud.png");
        var svc = new UnstuckService(input, frames, reader, TestMapMetadata(), timing: FastTiming(), delayAsync: (_, _) => Task.CompletedTask);

        var res = await svc.UnstuckAsync(RescueIntent.NorthOnly, CancellationToken.None);
        Assert.Equal(RescueText.Cooling, res.Text);
        Assert.False(res.Confirmed);
        Assert.True(res.HudReady);
        Assert.NotNull(res.ReadyAtMs);
        Assert.DoesNotContain(RescueDialogReader.ConfirmClickPoint, input.Clicks);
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
