using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;
using Xunit;

using static BetterPetitPlanet.Test.NavigationV2.NavigationTestData;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class JumpReplayTest
{

    private sealed class RecordingInput : INavInput
    {
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport { get; } = new(0, 0, 2560, 1440, 144, 1);
        public ScreenMetricProfile Profile { get; } = ScreenMetricProfile.Cn2K;

        public List<(string Action, KeyMask Keys)> Events { get; } = [];
        public int SpacePressCount => Events.Count(e => e.Action == "Hold" && e.Keys.HasFlag(KeyMask.Space));
        public int MapKeyCount => Events.Count(e => e.Keys.HasFlag(KeyMask.M));
        public int ActiveKeyLeases { get; private set; }

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct)
        {
            Events.Add(("Press", keys));
            ActiveKeyLeases++;
            return ValueTask.FromResult<IAsyncDisposable>(new Lease(this, keys));
        }

        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
        {
            Events.Add(("Hold", keys));
            return Task.CompletedTask;
        }

        public Task ClickAsync(Uv target, CancellationToken ct) => Task.CompletedTask;
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => Task.CompletedTask;
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => Task.FromResult(0);
        public Task ReleaseAsync() { ActiveKeyLeases = 0; return Task.CompletedTask; }

        private sealed class Lease(RecordingInput owner, KeyMask keys) : IAsyncDisposable
        {
            private bool _released;
            public ValueTask DisposeAsync()
            {
                if (_released) return ValueTask.CompletedTask;
                _released = true;
                owner.ActiveKeyLeases = Math.Max(0, owner.ActiveKeyLeases - 1);
                owner.Events.Add(("Release", keys));
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class SequenceFrameSource : ICaptureFrameSource
    {
        private readonly Queue<(Func<Mat> Loader, long EndMs, string Id)> _frames;
        private readonly Action<long> _advanceClock;
        private readonly NormalizedViewport _vp;

        public SequenceFrameSource(
            IEnumerable<(Func<Mat> Loader, long EndMs, string Id)> frames,
            Action<long> advanceClock,
            NormalizedViewport? viewport = null)
        {
            _frames = new Queue<(Func<Mat>, long, string)>(frames);
            _advanceClock = advanceClock;
            _vp = viewport ?? new NormalizedViewport(0, 0, 2560, 1440, 144, 1);
        }

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_frames.Count == 0)
                return ValueTask.FromResult<CapturedFrame?>(null);
            var (loader, endMs, id) = _frames.Dequeue();
            _advanceClock(endMs);
            var mat = loader();
            return ValueTask.FromResult<CapturedFrame?>(new CapturedFrame(mat, _vp, Math.Max(0, endMs - 15), endMs, id, ownsImage: true));
        }
    }

    private sealed class PassiveAudioDiag(bool enabled) : IStepAudioDiagnostic
    {
        public bool Enabled => enabled;
        public int RecordedCount { get; private set; }
        public void RecordJumpTrigger(int stepIndex, long monoMs) => RecordedCount++;
    }

    [ReplayTheory(nameof(Phase02Dir))]
    [InlineData("up", KeyMask.W, 1.05)]
    [InlineData("up2", KeyMask.W, 1.05)]
    [InlineData("down", KeyMask.S, 0.95)]
    [InlineData("down2", KeyMask.S, 0.95)]
    public async Task RealPhase03DoubleStepSequences_FireExactlyTwoJumpsWithZeroMapOpens(
        string folder, KeyMask direction, double minExpectedSecondGapSec)
    {
        string templatePath = Path.Combine(Phase02Dir, "east.png");
        string eventsPath = Path.Combine(Phase02Dir, "events.jsonl");
        string seqDir = Path.Combine(Phase02Dir, folder);
        Assert.True(File.Exists(templatePath), $"Missing Phase 0.3 reference image: {templatePath}");
        Assert.True(File.Exists(eventsPath), $"Missing Phase 0.3 events log: {eventsPath}");
        Assert.True(Directory.Exists(seqDir), $"Missing Phase 0.3 jump directory: {seqDir}");

        var timedFrames = LoadTimedFramesFromEvents(eventsPath, folder, Phase02Dir);
        Assert.True(timedFrames.Count >= 30, $"Expected >=30 frames for {folder}, got {timedFrames.Count}");

        using var detector = SpacePromptDetector.FromAssetFile(templatePath);
        long nowMs = 0;
        var input = new RecordingInput();
        var frameSource = new SequenceFrameSource(
            timedFrames.Select(f => ((Func<Mat>)(() => Cv2.ImRead(f.Path, ImreadModes.Color)), f.RelMs, f.Name)),
            t => nowMs = Math.Max(nowMs, t));

        var executor = new StepSequenceExecutor(
            input,
            frameSource,
            detector,
            twin: null,
            audioDiag: null,
            options: new StepSequenceOptions { PollInterval = TimeSpan.Zero },
            clockMs: () => nowMs,
            delayAsync: (_, _) => Task.CompletedTask);

        var result = await executor.ExecuteAsync(direction, expectedSteps: 2, ImmutableArray<NavEdge>.Empty, CancellationToken.None);

        Assert.True(result.Succeeded, $"Sequence '{folder}' failed: {result.FailureCode} ({result.Evidence})");
        Assert.Equal(2, result.ExecutedSteps);
        Assert.Equal(2, result.Triggers.Length);
        Assert.Equal(2, input.SpacePressCount);
        Assert.Equal(0, result.MapOpens);
        Assert.Equal(0, input.MapKeyCount);
        Assert.Equal(0, input.ActiveKeyLeases);

        // Direction key held continuously across both steps: exactly 1 Press and 1 Release.
        Assert.Equal(1, input.Events.Count(e => e.Action == "Press" && e.Keys == direction));
        Assert.Equal(1, input.Events.Count(e => e.Action == "Release" && e.Keys == direction));

        // Phase 0.3 thresholds: both >0.79, both disappeared <0.45, second gap >= 0.95s.
        Assert.All(result.Triggers, t =>
        {
            Assert.True(t.PromptScore > 0.79, $"Expected score > 0.79, got {t.PromptScore:F3}");
            Assert.True(t.DisappearedConfirmed, $"Step {t.StepIndex} disappearance not confirmed.");
        });

        double gapSec = (result.Triggers[1].DownMs - result.Triggers[0].DownMs) / 1000.0;
        Assert.True(gapSec >= 0.95, $"Second jump fired too early: {gapSec:F3}s");
        Assert.True(gapSec >= minExpectedSecondGapSec - 0.05, $"Unexpected second jump gap for {folder}: {gapSec:F3}s");
    }

    [Fact]
    public async Task NoPromptPresent_NeverPressesSpaceAndZeroMapOpens()
    {
        using var template = BuildSyntheticPromptPatch();
        using var detector = new SpacePromptDetector(template, new StepSequenceOptions { RequireColorPreScreen = false }, ownsTemplate: false);
        long nowMs = 0;
        var input = new RecordingInput();

        var frames = Enumerable.Range(0, 45).Select(i =>
            ((Func<Mat>)(() => new Mat(720, 1280, MatType.CV_8UC3, new Scalar(30, 35, 30))), (long)(i * 80), $"dark-{i}"));
        var source = new SequenceFrameSource(frames, t => nowMs = Math.Max(nowMs, t), new NormalizedViewport(0, 0, 1280, 720, 96, 1));
        var audio = new PassiveAudioDiag(enabled: false);

        var executor = new StepSequenceExecutor(
            input, source, detector, twin: null, audioDiag: audio,
            options: new StepSequenceOptions
            {
                ReferenceWidth = 1280, ReferenceHeight = 720,
                RequireColorPreScreen = false,
                PollInterval = TimeSpan.Zero,
                ApproachTimeoutSeconds = 2.0
            },
            clockMs: () => nowMs,
            delayAsync: (_, _) => Task.CompletedTask);

        var res = await executor.ExecuteAsync(KeyMask.W, expectedSteps: 1, ImmutableArray<NavEdge>.Empty, CancellationToken.None);

        Assert.False(res.Succeeded);
        Assert.Equal("PromptNotAppeared", res.FailureCode);
        Assert.Equal(0, res.ExecutedSteps);
        Assert.Equal(0, input.SpacePressCount);
        Assert.Equal(0, res.MapOpens);
        Assert.Equal(0, input.ActiveKeyLeases);
        Assert.Equal(0, audio.RecordedCount);
    }

    [Fact]
    public async Task PromptNeverDisappears_NeverDoubleFiresSpace()
    {
        using var template = BuildSyntheticPromptPatch();
        using var detector = new SpacePromptDetector(template, new StepSequenceOptions
        {
            ReferenceWidth = 1280, ReferenceHeight = 720, RequireColorPreScreen = false
        }, ownsTemplate: false);

        long nowMs = 0;
        var input = new RecordingInput();

        // Prompt stays permanently lit on every single frame (never drops below 0.45).
        var frames = Enumerable.Range(0, 40).Select(i =>
            ((Func<Mat>)(() => BuildFrameWithPrompt(1280, 720, template)), (long)(i * 80), $"stuck-lit-{i}"));
        var source = new SequenceFrameSource(frames, t => nowMs = Math.Max(nowMs, t), new NormalizedViewport(0, 0, 1280, 720, 96, 1));

        var executor = new StepSequenceExecutor(
            input, source, detector, twin: null,
            options: new StepSequenceOptions
            {
                ReferenceWidth = 1280, ReferenceHeight = 720,
                RequireColorPreScreen = false,
                PollInterval = TimeSpan.Zero,
                DarkConfirmTimeoutSeconds = 0.65
            },
            clockMs: () => nowMs,
            delayAsync: (_, _) => Task.CompletedTask);

        var res = await executor.ExecuteAsync(KeyMask.W, expectedSteps: 2, ImmutableArray<NavEdge>.Empty, CancellationToken.None);

        Assert.False(res.Succeeded);
        Assert.Equal("PromptDidNotDisappear", res.FailureCode);
        Assert.Equal(1, input.SpacePressCount);
        Assert.Equal(0, res.MapOpens);
        Assert.Equal(0, input.ActiveKeyLeases);
    }

    private static List<(string Path, long RelMs, string Name)> LoadTimedFramesFromEvents(string eventsPath, string folder, string rootDir)
    {
        string prefix = folder + "/";
        var raw = new List<(string Path, double StartSec, double EndSec, string Name)>();
        foreach (string line in File.ReadLines(eventsPath))
        {
            if (!line.Contains($"\"{prefix}", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("event", out var ev) || ev.GetString() != "frame") continue;
            if (!root.TryGetProperty("name", out var nameProp)) continue;
            string? name = nameProp.GetString();
            if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            double a = root.GetProperty("a").GetDouble();
            double b = root.GetProperty("b").GetDouble();
            string full = Path.Combine(rootDir, name.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full)) raw.Add((full, a, b, name));
        }

        if (raw.Count == 0) return [];
        double origin = raw[0].StartSec;
        return raw.Select(r => (r.Path, (long)Math.Round(Math.Max(0, (r.EndSec - origin) * 1000.0)), r.Name)).ToList();
    }

    [Theory]
    [InlineData(1679, 90.024622, 70)]
    [InlineData(-1679, 269.975378, 70)]
    [InlineData(1679, 90.024622, 0)]
    public async Task QuantizedTurn_PreservesActualHeadingThroughJump(int dx, double yaw, int preTurnMs)
    {
        var (grid, _) = Fixture.Terrace();
        var start = new CellId(4, 2, 1);
        var twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(start, 180));
        twin.Apply(new MotionEvent(1, 0, MotionEventKind.CameraDx, KeyMask.None, dx, 0, 0, true));
        Assert.Equal(yaw, twin.Current.State.CameraYawDeg, 6);
        Assert.Equal(89.975378, Math.Abs(yaw - 180), 6);
        Assert.Equal(.2816, MotionProfile.LossSeconds(KeyMask.W, 180, yaw));
        using var patch = BuildSyntheticPromptPatch();
        var opts = new StepSequenceOptions { ReferenceWidth = 1280, ReferenceHeight = 720,
            RequireColorPreScreen = false, PollInterval = TimeSpan.Zero };
        using var detector = new SpacePromptDetector(patch, opts);
        long now = 0;
        var input = new RecordingInput();
        var frames = new SequenceFrameSource([
            (() => BuildFrameWithPrompt(1280, 720, patch), 850, "lit"),
            (() => new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black), 1850, "dark")
        ], ms => now = ms);
        var executor = new StepSequenceExecutor(input, frames, detector, twin, options: opts,
            clockMs: () => now, delayAsync: (d, _) => { now += (long)d.TotalMilliseconds; return Task.CompletedTask; });
        var target = dx > 0 ? new CellId(6, 2, 2) : new CellId(2, 2, 0);
        var edge = grid.EdgesFrom(start).Single(e => e.To == target);
        var segment = new RouteSegment(SegmentKind.SingleStep, [edge], KeyMask.W | KeyMask.Space,
            0, null, 0, 0, 0, false, twin.Current.State) { PreTurnMs = preTurnMs };
        var result = await executor.ExecuteSegmentAsync(segment, CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(1, input.SpacePressCount);
        Assert.Equal(preTurnMs > 0 ? 2 : 1, input.Events.Count(e => e == ("Press", KeyMask.W)));
        Assert.Equal(KeyMask.None, twin.Current.State.ActiveKeys);
        Assert.Equal(yaw, twin.Current.State.BodyYawDeg, 6);
        Assert.Equal(target.Layer, twin.Current.State.Layer);
        Assert.Equal(MotionPhase.Idle, twin.Current.Phase);
    }

    [Fact]
    public async Task UncalibratedDirectStep_PropagatesFirstErrorAndNeverFiresSpace()
    {
        var (grid, _) = Fixture.Terrace();
        var twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(new(4, 2, 1), 45));
        var input = new RecordingInput();
        using var detector = new SpacePromptDetector();
        var executor = new StepSequenceExecutor(input, new SequenceFrameSource([], _ => { }), detector, twin);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(KeyMask.W, 1, [], CancellationToken.None));
        Assert.Equal("Uncalibrated direct turn.", error.Message);
        Assert.Equal(0, input.SpacePressCount);
        Assert.Equal(0, input.ActiveKeyLeases);
    }

    private static Mat BuildSyntheticPromptPatch()
    {
        var patch = new Mat(69, 48, MatType.CV_8UC3, new Scalar(35, 60, 66));
        Cv2.Circle(patch, new Point(24, 24), 18, new Scalar(37, 190, 214), 4);
        Cv2.Circle(patch, new Point(24, 24), 10, new Scalar(24, 135, 176), -1);
        Cv2.Rectangle(patch, new Rect(10, 48, 28, 12), new Scalar(214, 231, 233), -1);
        return patch;
    }

    private static Mat BuildFrameWithPrompt(int width, int height, Mat patch)
    {
        var frame = new Mat(height, width, MatType.CV_8UC3, new Scalar(28, 32, 30));
        int x = (int)Math.Round(0.93594 * width);
        int y = (int)Math.Round(0.61111 * height);
        using var dst = new Mat(frame, new Rect(x, y, patch.Width, patch.Height));
        patch.CopyTo(dst);
        return frame;
    }
}
