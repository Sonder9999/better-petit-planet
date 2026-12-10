using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.RhythmGame;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test;

public sealed class RhythmGameIntegrationTest(ITestOutputHelper output)
{
    private static readonly RhythmRoi DefaultSceneRoi = new(0.35, 0.81, 0.31, 0.13);

    private static string ResolveAssetsDir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "RhythmGame");
        Assert.True(Directory.Exists(dir), $"RhythmGame assets not found at {dir}");
        return dir;
    }

    [Fact]
    public void RhythmEngine_RecordsAndSchedulesRelativeOffsets()
    {
        var engine = new RhythmEngine(new RhythmOptions { CompensationSeconds = 0.0 });
        Assert.Empty(engine.Accept(new RhythmAudioCue(RhythmCueKind.T, 10.000, 0.80)));
        Assert.Empty(engine.Accept(new RhythmAudioCue(RhythmCueKind.W, 10.550, 0.85)));
        Assert.Empty(engine.Accept(new RhythmAudioCue(RhythmCueKind.A, 11.370, 0.88)));
        Assert.Empty(engine.Accept(new RhythmAudioCue(RhythmCueKind.D, 11.640, 0.82)));

        var plan = engine.Accept(new RhythmAudioCue(RhythmCueKind.L, 12.180, 0.78));
        Assert.Equal(3, plan.Count);
        Assert.Equal(RhythmCueKind.W, plan[0].Kind);
        Assert.Equal(12.730, plan[0].DueSeconds, 3);
        Assert.Equal(RhythmCueKind.A, plan[1].Kind);
        Assert.Equal(13.550, plan[1].DueSeconds, 3);
        Assert.Equal(RhythmCueKind.D, plan[2].Kind);
        Assert.Equal(13.820, plan[2].DueSeconds, 3);

        var dueW = engine.DrainDue(12.735, out int dropped, out bool completed);
        Assert.Single(dueW);
        Assert.Equal(RhythmCueKind.W, dueW[0].Kind);
        Assert.Equal(0, dropped);
        Assert.False(completed);

        var dueA = engine.DrainDue(13.555, out dropped, out completed);
        Assert.Single(dueA);
        Assert.Equal(RhythmCueKind.A, dueA[0].Kind);
        Assert.Equal(0, dropped);
        Assert.False(completed);

        var dueD = engine.DrainDue(13.830, out dropped, out completed);
        Assert.Single(dueD);
        Assert.Equal(RhythmCueKind.D, dueD[0].Kind);
        Assert.Equal(0, dropped);
        Assert.True(completed);
    }

    [Fact]
    public void FusionCoordinator_IgnoresAudioCuesWhenSceneGateClosed()
    {
        var logs = new List<string>();
        var coord = new RhythmFusionCoordinator(
            new RhythmOptions(),
            firstBeatRecoveryEnabled: true,
            logSink: (lvl, evt, detail) => logs.Add($"{lvl}:{evt}"));

        // Scene not matched (e.g. standing outside stage watching others)
        coord.OnVisionFrame(new RhythmVisionFrame(new RhythmVisionState(false, "等待节奏游戏场景", 0.25), null), 1.0);
        coord.Tick(1.0, isTargetForeground: true, isAudioFresh: true);

        Assert.False(coord.OnAudioCue(new RhythmAudioCue(RhythmCueKind.T, 1.2, 0.90), 1.4));
        Assert.False(coord.OnAudioCue(new RhythmAudioCue(RhythmCueKind.W, 1.7, 0.90), 1.9));

        var snap = coord.BuildSnapshot(true, 2.0, true, false, RhythmAudioCaptureMode.ProcessLoopback, 1234, "test", []);
        Assert.Empty(snap.RecentEvents);
        Assert.Empty(snap.DemoOffsets);
        Assert.DoesNotContain(logs, l => l.Contains("audio.cue", StringComparison.Ordinal));
    }

    [Fact]
    public void RhythmEngine_AppendsLateListenTailNoteDuringReplaying()
    {
        var engine = new RhythmEngine(new RhythmOptions { CompensationSeconds = 0.0, CooldownSeconds = 0.12 });
        Assert.Empty(engine.Accept(new RhythmAudioCue(RhythmCueKind.T, 10.000, 0.80)));
        Assert.Empty(engine.Accept(new RhythmAudioCue(RhythmCueKind.W, 10.500, 0.85)));

        var plan = engine.Accept(new RhythmAudioCue(RhythmCueKind.L, 12.000, 0.78));
        Assert.Single(plan);

        // Tail note at 11.700s (inside [10.0, 12.0)) arrives after L switched phase to Replaying.
        Assert.True(engine.TryAppendLateNote(new RhythmAudioCue(RhythmCueKind.D, 11.700, 0.75), out var lateKey));
        Assert.NotNull(lateKey);
        Assert.Equal(RhythmCueKind.D, lateKey!.Kind);
        Assert.Equal(13.700, lateKey.DueSeconds, 3);
        Assert.Equal(1.700, lateKey.OffsetSeconds, 3);

        // Duplicate within cooldown must be rejected.
        Assert.False(engine.TryAppendLateNote(new RhythmAudioCue(RhythmCueKind.D, 11.750, 0.80), out _));

        // Note timestamp >= playerStart (12.0s) belongs to PLAY phase and must be rejected.
        Assert.False(engine.TryAppendLateNote(new RhythmAudioCue(RhythmCueKind.A, 12.100, 0.90), out _));

        var dueW = engine.DrainDue(12.510, out _, out bool completedW);
        Assert.Single(dueW);
        Assert.Equal(RhythmCueKind.W, dueW[0].Kind);
        Assert.False(completedW);

        var dueD = engine.DrainDue(13.710, out _, out bool completedD);
        Assert.Single(dueD);
        Assert.Equal(RhythmCueKind.D, dueD[0].Kind);
        Assert.True(completedD);
    }

    [Fact]
    public void FusionCoordinator_PreGatePrerollRecoversAnchorTWhenGateOpens()
    {
        var logs = new List<string>();
        var coord = new RhythmFusionCoordinator(
            new RhythmOptions { CompensationSeconds = 0.0 },
            firstBeatRecoveryEnabled: true,
            logSink: (lvl, evt, detail) => logs.Add($"{lvl}:{evt}:{detail}"));

        // Gate is closed while T cue arrives at t=1.50s
        coord.OnVisionFrame(new RhythmVisionFrame(new RhythmVisionState(false, "等待画面", 0.20), null), 1.40);
        coord.Tick(1.40, isTargetForeground: true, isAudioFresh: true);
        Assert.False(coord.OnAudioCue(new RhythmAudioCue(RhythmCueKind.T, 1.50, 0.88), 1.65));

        // Gate opens at t=1.80s (within 1.2s pre-roll window) and enters Host turn
        coord.OnVisionFrame(new RhythmVisionFrame(new RhythmVisionState(true, "节奏游戏", 0.95), null, RhythmTurnState.Unknown), 1.80);
        coord.Tick(1.80, isTargetForeground: true, isAudioFresh: true);
        coord.OnVisionFrame(new RhythmVisionFrame(new RhythmVisionState(true, "示范回合", 0.95), null, RhythmTurnState.Host, HostBannerScore: 0.90), 1.85);

        Assert.Contains(logs, l => l.Contains("audio.preroll.anchor_T", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Contains("turn.host.cached_audio_anchor", StringComparison.Ordinal));
    }

    [Fact]
    public void FusionCoordinator_AppendsLateListenNoteDuringPlayerTurn()
    {
        var logs = new List<string>();
        var coord = new RhythmFusionCoordinator(
            new RhythmOptions { CompensationSeconds = 0.0, CooldownSeconds = 0.12 },
            firstBeatRecoveryEnabled: true,
            logSink: (lvl, evt, detail) => logs.Add($"{lvl}:{evt}:{detail}"));

        // Open gate and enter Host turn
        coord.OnVisionFrame(new RhythmVisionFrame(new RhythmVisionState(true, "节奏游戏", 0.95), null, RhythmTurnState.Host, HostBannerScore: 0.92), 10.00);
        coord.Tick(10.00, isTargetForeground: true, isAudioFresh: true);
        coord.OnAudioCue(new RhythmAudioCue(RhythmCueKind.T, 10.00, 0.90), 10.10);
        coord.OnAudioCue(new RhythmAudioCue(RhythmCueKind.W, 10.50, 0.85), 10.70);

        // Switch to Player turn and schedule via audio L
        coord.OnVisionFrame(new RhythmVisionFrame(new RhythmVisionState(true, "演奏回合", 0.95), null, RhythmTurnState.Player, PlayerYellowGreenRatio: 0.30), 12.00);
        coord.OnAudioCue(new RhythmAudioCue(RhythmCueKind.L, 12.00, 0.88), 12.10);

        // Late-resolved tail note from LISTEN bar (t=11.60s) arrives during Player turn at 12.25s
        coord.OnAudioCue(new RhythmAudioCue(RhythmCueKind.D, 11.60, 0.78), 12.25);

        Assert.Contains(logs, l => l.Contains("audio.note.late_appended", StringComparison.Ordinal));

        var tickW = coord.Tick(12.51, isTargetForeground: true, isAudioFresh: true);
        Assert.Single(tickW.DueKeys);
        Assert.Equal(RhythmCueKind.W, tickW.DueKeys[0].Kind);

        var tickD = coord.Tick(13.61, isTargetForeground: true, isAudioFresh: true);
        Assert.Single(tickD.DueKeys);
        Assert.Equal(RhythmCueKind.D, tickD.DueKeys[0].Kind);
        Assert.True(tickD.RoundCompleted);
    }

    [Fact]
    public async Task TemplateDetector_HpssRecoversWeakPercussiveNoteMaskedByHarmonicTone()
    {
        string audioDir = Path.Combine(ResolveAssetsDir(), "audio");
        string profilePath = Path.Combine(audioDir, "profile.json");
        var detector = await RhythmTemplateDetector.LoadAsync(profilePath);
        var wWave = await RhythmWaveFile.ReadAsync(Path.Combine(audioDir, "W.wav"));

        int sr = detector.SampleRate;
        int totalSamples = sr * 3; // 3 seconds
        var mix = new float[totalSamples];

        // Strong sustained harmonic chord bed (330Hz + 440Hz + 660Hz)
        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / sr;
            mix[i] = (float)(0.25 * Math.Sin(2 * Math.PI * 330 * t)
                           + 0.25 * Math.Sin(2 * Math.PI * 440 * t)
                           + 0.20 * Math.Sin(2 * Math.PI * 660 * t));
        }

        // Embed W template at t = 1.0s at reduced amplitude so harmonic bed masks it
        int insertAt = sr;
        for (int i = 0; i < wWave.Samples.Length && insertAt + i < totalSamples; i++)
        {
            mix[insertAt + i] += 0.38f * wWave.Samples[i];
        }

        var detected = new List<RhythmAudioCue>();
        for (int pos = 0; pos < totalSamples; pos += 220)
        {
            int len = Math.Min(220, totalSamples - pos);
            detected.AddRange(detector.Push(mix.AsSpan(pos, len)));
        }

        Assert.Contains(detected, c => c.Kind == RhythmCueKind.W && Math.Abs(c.TimeSeconds - 1.0) < 0.08);
    }

    [Fact]
    public void VisionAnalyzer_PreviewTargetsHostGestureRoiInsteadOfWasdButtons()
    {
        string visionDir = Path.Combine(ResolveAssetsDir(), "vision");
        using var vision = new RhythmVisionAnalyzer(visionDir, DefaultSceneRoi, 0.80);
        Assert.True(vision.HasTurnBanners);
        Assert.True(vision.HasPoseTemplates);

        using var dummyFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(30, 40, 50));
        var result = vision.AnalyzeFullFrame(dummyFrame, 1.0, encodePreview: true);

        Assert.NotNull(result.PreviewPng);
        Assert.NotEmpty(result.PreviewPng);

        using var decoded = Cv2.ImDecode(result.PreviewPng, ImreadModes.Unchanged);
        Assert.False(decoded.Empty());
        Assert.Equal(3, decoded.Channels());
        // HostPreviewRoi (0.20 * 1920 = 384, 0.39 * 1080 = 421) is portrait (height > width),
        // whereas the bottom WASD scene ROI (0.31 * 1920 = 595, 0.13 * 1080 = 140) is wide landscape.
        Assert.True(decoded.Height > decoded.Width,
            $"Expected host gesture ROI preview (portrait), got {decoded.Width}x{decoded.Height}");
    }

    [Fact]
    public async Task ProcessLoopbackAudioCapture_ActivatesForProcessTreeOnWindows11()
    {
        string profilePath = Path.Combine(ResolveAssetsDir(), "audio", "profile.json");
        var detector = await RhythmTemplateDetector.LoadAsync(profilePath);

        var logs = new List<string>();
        await using var capture = new ProcessLoopbackAudioCapture(
            detector,
            detector.SampleRate,
            RhythmAudioCaptureMode.ProcessLoopback,
            Environment.ProcessId,
            (lvl, msg) => logs.Add($"[{lvl}] {msg}"));

        capture.Start();
        await Task.Delay(250);

        foreach (var line in logs) output.WriteLine(line);
        output.WriteLine($"ActiveMode={capture.ActiveMode}, BoundPid={capture.BoundProcessId}, Format={capture.FormatDescription}, Clock={capture.Clock.Seconds:F3}s");

        Assert.Equal(RhythmAudioCaptureMode.ProcessLoopback, capture.ActiveMode);
        Assert.Equal(Environment.ProcessId, capture.BoundProcessId);
        Assert.True(capture.Clock.IsFresh(1000));
        Assert.True(capture.Clock.Seconds > 0.05);
    }

    [LocalAssetTheory(TestAssetKeys.RhythmVideosDir, TestAssetKeys.RhythmAudioDir)]
    [Trait("Category", "VideoReplay")]
    [InlineData("01_20261206_192306_sample.mp4", "video1.wav")]
    [InlineData("02_20261206_192759_sample.mp4", "video2.wav")]
    [InlineData("03_20261206_203603_hard.mp4", "video3_hard.wav")]
    [InlineData("04_20261206_205054_hard.mp4", "video4_hard.wav")]
    public async Task OfflineVideoReplay_DualChannelFusion(string videoFileName, string wavFileName)
    {
        string videoPath = Path.Combine(TestAssetPaths.RhythmVideosDir!, videoFileName);
        string wavPath = Path.Combine(TestAssetPaths.RhythmAudioDir!, wavFileName);
        Assert.True(File.Exists(videoPath), $"Video fixture not found: {videoPath}");
        Assert.True(File.Exists(wavPath), $"Audio fixture not found: {wavPath}");

        string assetsDir = ResolveAssetsDir();
        var detector = await RhythmTemplateDetector.LoadAsync(Path.Combine(assetsDir, "audio", "profile.json"));
        using var vision = new RhythmVisionAnalyzer(Path.Combine(assetsDir, "vision"), DefaultSceneRoi, 0.80);

        var wave = await RhythmWaveFile.ReadAsync(wavPath);
        Assert.Equal(detector.SampleRate, wave.SampleRate);

        var scheduledLogs = new List<string>();
        var cueLogs = new List<string>();
        var visionNoteLogs = new List<string>();
        var turnLogs = new List<string>();
        var expiredCount = 0;

        var coordinator = new RhythmFusionCoordinator(
            new RhythmOptions { MinimumConfidence = 0.54, CooldownSeconds = 0.12, CompensationSeconds = 0.0 },
            firstBeatRecoveryEnabled: true,
            logSink: (level, evt, detail) =>
            {
                if (evt == "round.scheduled") scheduledLogs.Add($"[{evt}] {detail}");
                else if (evt == "vision.note.detected") visionNoteLogs.Add($"[{evt}] {detail}");
                else if (evt == "turn.changed") turnLogs.Add($"[{evt}] {detail}");
                else if (evt == "audio.cue" && level == "Info") cueLogs.Add($"[{evt}] {detail}");
            });

        using var cap = new VideoCapture(videoPath);
        Assert.True(cap.IsOpened(), $"Failed to open video: {videoPath}");
        double fps = cap.Fps > 1 ? cap.Fps : 60.0;
        int frameStep = Math.Max(1, (int)Math.Round(fps / 30.0)); // ~30 Hz vision polling matching live 33ms
        int totalFrames = cap.FrameCount;
        double durationSec = (double)wave.Samples.Length / wave.SampleRate;

        // Pre-compute audio chunk stepping at 10ms (220 samples) interleaved with ~33ms vision frames
        int audioPos = 0;
        int audioChunk = 220; // ~10ms
        int nextFrameIndex = 0;
        using var mat = new Mat();

        int sceneMatchFrames = 0;
        int sampledFrames = 0;
        int totalDueKeys = 0;

        while (audioPos < wave.Samples.Length)
        {
            int start = audioPos;
            int count = Math.Min(audioChunk, wave.Samples.Length - audioPos);
            audioPos += count;
            double now = (double)audioPos / wave.SampleRate;

            // Advance video frames up to 'now'
            while (nextFrameIndex < totalFrames && (nextFrameIndex / fps) <= now)
            {
                if (!cap.Read(mat) || mat.Empty()) { nextFrameIndex = totalFrames; break; }
                if (nextFrameIndex % frameStep == 0)
                {
                    sampledFrames++;
                    var frame = vision.AnalyzeFullFrame(mat, nextFrameIndex / fps, encodePreview: false);
                    if (frame.State.IsGameScene) sceneMatchFrames++;
                    coordinator.OnVisionFrame(frame, nextFrameIndex / fps);
                }
                nextFrameIndex++;
            }

            // Push audio cues detected in this chunk
            var cues = detector.Push(wave.Samples.AsSpan(start, count));
            foreach (var cue in cues)
            {
                coordinator.OnAudioCue(cue, now);
            }

            // Tick scheduler
            var tick = coordinator.Tick(now, isTargetForeground: true, isAudioFresh: true);
            totalDueKeys += tick.DueKeys.Count;
            expiredCount += tick.DroppedExpiredCount;
        }

        output.WriteLine($"=== VIDEO: {Path.GetFileName(videoPath)} ({durationSec:F1}s, {fps:F1}fps) ===");
        output.WriteLine($"Vision sampled={sampledFrames}, sceneMatched={sceneMatchFrames} ({(sampledFrames > 0 ? 100.0 * sceneMatchFrames / sampledFrames : 0):F1}%)");
        output.WriteLine($"Turns={turnLogs.Count}, AudioCues={cueLogs.Count}, VisionNotes={visionNoteLogs.Count}, ScheduledRounds={scheduledLogs.Count}, CompletedRounds={coordinator.CompletedRounds}, DueKeys={totalDueKeys}, Expired={expiredCount}");
        foreach (var s in scheduledLogs) output.WriteLine("  " + s);

        Assert.True(sceneMatchFrames > 100, "Expected game scene to match during rhythm gameplay.");
        Assert.True(scheduledLogs.Count >= 5, $"Expected multiple rhythm rounds scheduled, got {scheduledLogs.Count}.");
        Assert.True(totalDueKeys >= 15, $"Expected >=15 rhythm keys dispatched, got {totalDueKeys}.");
        Assert.Equal(0, expiredCount);
    }
}
