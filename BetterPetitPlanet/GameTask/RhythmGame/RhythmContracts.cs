using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask.RhythmGame;

public enum RhythmCueKind { T, L, W, A, D }

public enum RhythmRoundPhase { Waiting, Recording, Replaying }

public enum RhythmTurnState { Unknown, Host, Player }

public enum RhythmAudioCaptureMode
{
    ProcessLoopback = 0,
    SystemLoopback = 1
}

public sealed record RhythmAudioCue(RhythmCueKind Kind, double TimeSeconds, double Confidence);

public sealed record RhythmPlannedKey(RhythmCueKind Kind, double DueSeconds, double OffsetSeconds);

public sealed record RhythmVisionState(bool IsGameScene, string Phase, double Confidence);

public sealed record RhythmGestureReading(
    RhythmCueKind Kind,
    double Score,
    double Margin,
    double TimeSeconds,
    double ScoreA = 0,
    double ScoreW = 0,
    double ScoreD = 0);

public sealed record RhythmVisionFrame(
    RhythmVisionState State,
    byte[]? PreviewPng,
    RhythmTurnState Turn = RhythmTurnState.Unknown,
    RhythmGestureReading? Gesture = null,
    double HostBannerScore = 0,
    double PlayerYellowGreenRatio = 0);

public sealed record RhythmEngineStatus(
    RhythmRoundPhase Phase,
    IReadOnlyList<RhythmAudioCue> Recorded,
    IReadOnlyList<RhythmPlannedKey> Pending,
    string Message);

public sealed record RhythmOptions
{
    public double MinimumConfidence { get; init; } = 0.54;
    public double CooldownSeconds { get; init; } = 0.12;
    public double CompensationSeconds { get; init; }
    public double MaximumRoundSeconds { get; init; } = 60;
    public double LateToleranceSeconds { get; init; } = 0.09;
}

public sealed record RhythmRoi(double X, double Y, double Width, double Height);

public sealed record RhythmSessionSnapshot(
    bool IsRunning,
    RhythmEngineStatus Engine,
    double? HostStartSeconds,
    double ClockSeconds,
    RhythmVisionState Vision,
    RhythmTurnState Turn,
    bool IsTargetForeground,
    bool SendInputEnabled,
    RhythmAudioCaptureMode ActiveAudioMode,
    int TargetProcessId,
    string AudioFormatDescription,
    int CompletedRounds,
    int DispatchedKeyCount,
    IReadOnlyList<string> RecentEvents,
    IReadOnlyList<string> DemoOffsets,
    IReadOnlyList<string> PendingQueue,
    IReadOnlyList<string> RecentLogs,
    byte[]? PreviewPng,
    RhythmGestureReading? LatestGesture = null);

public interface IRhythmCueDetector
{
    int SampleRate { get; }
    IReadOnlyList<RhythmAudioCue> Push(ReadOnlySpan<float> samples);
    void Reset();
}

public interface IRhythmAudioSource : IAsyncDisposable
{
    RhythmCaptureClock Clock { get; }
    RhythmAudioCaptureMode ActiveMode { get; }
    string FormatDescription { get; }
    int BoundProcessId { get; }
    event Action<RhythmAudioCue>? CueDetected;
    event Action<Exception>? Failed;
    void Start();
}

public interface IRhythmKeyOutput
{
    bool IsTargetForeground { get; }
    Task PressAsync(RhythmCueKind kind, int holdMilliseconds, CancellationToken cancellationToken);
    void ReleaseAll();
}
