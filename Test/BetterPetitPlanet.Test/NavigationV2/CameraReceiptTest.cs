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
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;
using Xunit;

using static BetterPetitPlanet.Test.NavigationV2.NavigationTestData;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class CameraReceiptTest
{

    private sealed class RecordingCameraInput : INavInput
    {
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport { get; } = new(0, 0, 2560, 1440, 144, 1);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public List<(int Dx, int Dy)> Moves { get; } = [];
        public int CancelAfterMoveCount { get; set; } = int.MaxValue;
        public CancellationTokenSource? CancelTarget { get; set; }

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
            ValueTask.FromResult<IAsyncDisposable>(new NoopDispose());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) => Task.CompletedTask;
        public Task ClickAsync(Uv target, CancellationToken ct) => Task.CompletedTask;
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseAsync() => Task.CompletedTask;

        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int dx = (int)Math.Round(dxWidths * Viewport.Width);
            int dy = (int)Math.Round(dyHeights * Viewport.Height);
            Moves.Add((dx, dy));
            if (Moves.Count >= CancelAfterMoveCount)
                CancelTarget?.Cancel();
            return Task.FromResult(Math.Abs(dx) >= Math.Abs(dy) ? dx : dy);
        }

        private sealed class NoopDispose : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class StubGrid : INavGridProvider
    {
        public MapMetadata Metadata { get; } = new(
            new MapKey("cam-test", "1"),
            new GridSpec(20, 20, 0.6, 0.6, 0),
            null, null, ImmutableArray<Anchor>.Empty, true, true);
        public IEnumerable<NavCell> Cells => [new NavCell(new CellId(10, 10, 0), 0, Region.OpenArea, Surface.Clear, 1.0, 0, null, null, null)];
        public bool TryGet(CellId id, out NavCell cell)
        {
            cell = new NavCell(id, 0, Region.OpenArea, Surface.Clear, 1.0, 0, null, null, null);
            return id.Col is >= 0 and < 20 && id.Row is >= 0 and < 20 && id.Layer == 0;
        }
        public ImmutableArray<NavCell> At(int col, int row) =>
            TryGet(new CellId(col, row, 0), out var c) ? [c] : ImmutableArray<NavCell>.Empty;
        public ImmutableArray<NavEdge> EdgesFrom(CellId from) => ImmutableArray<NavEdge>.Empty;
    }

    private sealed class MatSequenceSource(params Mat[] mats) : ICaptureFrameSource
    {
        private readonly Queue<Mat> _queue = new(mats);
        private Mat _last = mats[^1];
        private int _idx;

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            var m = _queue.Count > 0 ? _queue.Dequeue() : _last;
            _last = m;
            var vp = new NormalizedViewport(0, 0, m.Width, m.Height, 144, 1);
            return ValueTask.FromResult<CapturedFrame?>(new CapturedFrame(m.Clone(), vp, _idx * 100L, _idx * 100L + 10, $"pitch#{_idx++}"));
        }
    }

    private static NavigationDigitalTwin CreateTwin()
    {
        var initial = new TwinFrame(
            Seq: 0, MonoMs: 0,
            State: new TwinState(10, 10, 0, 0, 0, 0, 0, KeyMask.None, 0, 0),
            Phase: MotionPhase.Idle, PositionValid: true, BodyKnown: true, NorthTrusted: true, PitchLocked: true, OverlayVersion: 0);
        return new NavigationDigitalTwin(new StubGrid(), new MotionProfile(), initial);
    }

    [Theory]
    [InlineData(45.0, 839, 42, 19)]
    [InlineData(90.0, 1679, 84, 19)]
    [InlineData(180.0, 3357, 168, 17)]
    [InlineData(-90.0, -1679, 84, -19)]
    [InlineData(-180.0, -3357, 168, -17)]
    public void PlanSteps_Cn2K_MatchesPhase02MeasurementsExactly(
        double angleDeg, int expectedTotalDx, int expectedStepCount, int expectedTailStep)
    {
        var vp = new NormalizedViewport(0, 0, 2560, 1440, 144, 1);
        var steps = ReversibleCamera.PlanSteps(angleDeg, vp, ScreenMetricProfile.Cn2K);

        Assert.Equal(expectedStepCount, steps.Length);
        Assert.Equal(expectedTotalDx, steps.Sum());
        Assert.Equal(expectedTailStep, steps[^1]);
        for (int i = 0; i < steps.Length - 1; i++)
            Assert.Equal(Math.Sign(expectedTotalDx) * 20, steps[i]);
    }

    [Fact]
    public async Task TurnAndRestore_Plus90Minus90_NetReceiptIsZero_AndTwinReturnsToNorth()
    {
        var input = new RecordingCameraInput();
        var twin = CreateTwin();
        long now = 100;
        var camera = new ReversibleCamera(input, twin, settleDelay: TimeSpan.Zero, clockMs: () => now += 10, delayAsync: (_, _) => Task.CompletedTask);

        var receipt90 = await camera.TurnAsync(90.0, CancellationToken.None);
        Assert.Equal(1679, receipt90.NetDx);
        Assert.Equal(1, camera.PendingDepth);
        Assert.True(camera.NorthTrusted);
        Assert.InRange(twin.Current.State.CameraOffsetFromNorthDeg, 90.0 - 0.1, 90.0 + 0.1);

        var receipt45 = await camera.TurnAsync(45.0, CancellationToken.None);
        Assert.Equal(839, receipt45.NetDx);
        Assert.Equal(2, camera.PendingDepth);

        // Out-of-order restore (bottom of stack first) must be rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() => camera.RestoreAsync(receipt90, CancellationToken.None));

        var restore45 = await camera.RestoreAsync(receipt45, CancellationToken.None);
        Assert.Equal(-839, restore45.NetDx);
        var restore90 = await camera.RestoreAsync(receipt90, CancellationToken.None);
        Assert.Equal(-1679, restore90.NetDx);

        Assert.Equal(0, camera.PendingDepth);
        Assert.Equal(0, camera.CumulativeNetDx);
        Assert.Equal(0, input.Moves.Sum(m => m.Dx));
        Assert.InRange(Math.Abs(twin.Current.State.CameraOffsetFromNorthDeg), 0, 1e-9);
        Assert.True(camera.NorthTrusted);
        Assert.True(twin.Current.NorthTrusted);
    }

    [Fact]
    public async Task CancelMidTurn_DoesNotCounterRotate_AndInvalidatesNorthTrusted()
    {
        using var cts = new CancellationTokenSource();
        var input = new RecordingCameraInput { CancelAfterMoveCount = 10, CancelTarget = cts };
        var twin = CreateTwin();
        long now = 100;
        var camera = new ReversibleCamera(input, twin, settleDelay: TimeSpan.Zero, clockMs: () => now += 10, delayAsync: (_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => camera.TurnAsync(90.0, cts.Token));

        // Exactly 10 positive steps delivered; ZERO negative counter-rotation steps!
        Assert.Equal(10, input.Moves.Count);
        Assert.All(input.Moves, m => Assert.Equal(20, m.Dx));
        Assert.Equal(200, camera.CumulativeNetDx);
        Assert.Equal(0, camera.PendingDepth);
        Assert.False(camera.NorthTrusted);
        Assert.False(twin.Current.NorthTrusted);
    }

    [ReplayFact(nameof(Phase01Dir))]
    public async Task PitchLock_RealPhase01PitchFrames_ConvergesPurelyVertically_AndRejectsBlankTexture()
    {
        string p0Path = Path.Combine(Phase01Dir, "pitch0.png");
        string p1Path = Path.Combine(Phase01Dir, "pitch1.png");
        string p4Path = Path.Combine(Phase01Dir, "pitch4.png");
        string p5Path = Path.Combine(Phase01Dir, "pitch5.png");
        string p6Path = Path.Combine(Phase01Dir, "pitch6.png");
        Assert.True(File.Exists(p4Path) && File.Exists(p5Path), $"Missing Phase 0.1 pitch screenshots in {Phase01Dir}");

        using var p0 = Cv2.ImRead(p0Path, ImreadModes.Color);
        using var p1 = Cv2.ImRead(p1Path, ImreadModes.Color);
        using var p4 = Cv2.ImRead(p4Path, ImreadModes.Color);
        using var p5 = Cv2.ImRead(p5Path, ImreadModes.Color);
        using var p6 = Cv2.ImRead(p6Path, ImreadModes.Color);

        var opts = new PitchLockOptions { BatchSettle = TimeSpan.Zero };
        var earlyShift = PitchLock.MeasureStaticShift(p0, p1, opts.StaticTextureRoi);
        var convergedShift = PitchLock.MeasureStaticShift(p4, p5, opts.StaticTextureRoi);
        var convergedShift2 = PitchLock.MeasureStaticShift(p5, p6, opts.StaticTextureRoi);

        Assert.True(Math.Abs(earlyShift.ShiftYNorm) > 0.05);
        Assert.True(convergedShift.HasTexture);
        Assert.True(Math.Abs(convergedShift.ShiftXNorm) < 0.001);
        Assert.True(Math.Abs(convergedShift.ShiftYNorm) < 0.001);
        Assert.True(convergedShift.Response > 0.90);
        Assert.True(convergedShift2.Response > 0.90);

        // End-to-end PitchLock using pitch4 -> pitch5: sends 64 + 20 = 84 pure vertical steps.
        var input = new RecordingCameraInput();
        var pitchLock = new PitchLock(input, new MatSequenceSource(p4, p5), opts, (_, _) => Task.CompletedTask);
        var result = await pitchLock.LockAsync(CancellationToken.None);

        Assert.True(result.Verified);
        Assert.Equal(84, result.TotalStepsSent);
        Assert.All(input.Moves, m => { Assert.Equal(0, m.Dx); Assert.True(m.Dy > 0); });

        // Uniform blank frame -> PitchUnverified (insufficient texture).
        using var blank = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(120, 120, 120));
        var blankInput = new RecordingCameraInput();
        var blankLock = new PitchLock(blankInput, new MatSequenceSource(blank, blank), opts, (_, _) => Task.CompletedTask);
        var blankRes = await blankLock.LockAsync(CancellationToken.None);
        Assert.False(blankRes.Verified);
        Assert.Contains("PitchUnverified", blankRes.FailureReason);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(12, 0, false)]
    [InlineData(0, 8, false)]
    public async Task PitchLock_RejectsGlobalDriftButIgnoresLocalNoise(int dx, int dy, bool expected)
    {
        using var texture = new Mat(750, 1320, MatType.CV_8UC3);
        Cv2.Randu(texture, Scalar.All(80), Scalar.All(150));
        using var a = new Mat(texture, new Rect(0, 0, 1280, 720));
        using var crop = new Mat(texture, new Rect(dx, dy, 1280, 720));
        using var b = crop.Clone();
        using var c = new Mat(texture, new Rect(dx * 2, dy * 2, 1280, 720));
        using var patch = new Mat(b, new Rect(455, 101, 120, 186));
        Cv2.Randu(patch, Scalar.All(0), Scalar.All(255));
        var pitch = new PitchLock(new RecordingCameraInput(), new MatSequenceSource(a, b, c),
            delayAsync: (_, _) => Task.CompletedTask);
        var result = await pitch.LockAsync(CancellationToken.None);
        Assert.Equal(expected, result.Verified);
        Assert.Equal(expected ? 84 : 104, result.TotalStepsSent);
    }
}
