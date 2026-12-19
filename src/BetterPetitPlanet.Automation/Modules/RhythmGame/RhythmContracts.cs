using System.Collections.Immutable;
using System.Drawing;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

public enum RhythmCueKind { T, L, W, A, D }
public enum RhythmRoundPhase { Waiting, Recording, Replaying }
public enum RhythmTurnState { Unknown, Host, Player }
public enum RhythmAudioCaptureMode { ProcessLoopback, SystemLoopback }
public enum RhythmStatusCode
{
    WaitingForHost, Recording, Replaying, RoundTimedOut, TooManyNotes, LateNoteAppended,
    ExpiredKeys, RoundCompleted, SceneLost, AudioStalled, VisualHostStart, AudioHostStart
}

public sealed record RhythmAudioCue(RhythmCueKind Kind, double TimeSeconds, double Confidence);
public sealed record RhythmPlannedKey(RhythmCueKind Kind, double DueSeconds, double OffsetSeconds);
public sealed record RhythmVisionState(bool IsGameScene, double Confidence);

public sealed record RhythmGestureReading(RhythmCueKind Kind, double Score, double Margin, double TimeSeconds,
    double ScoreA = 0, double ScoreW = 0, double ScoreD = 0);

public sealed record RhythmPreview(CaptureFrame Image, Rectangle TurnBannerBounds, Rectangle HostGestureBounds);

public sealed record RhythmVisionFrame(RhythmVisionState State, RhythmPreview? Preview = null,
    RhythmTurnState Turn = RhythmTurnState.Unknown, RhythmGestureReading? Gesture = null,
    double HostBannerScore = 0, double PlayerYellowGreenRatio = 0)
{
    internal bool HasConfirmedPlayerTurn => State.IsGameScene && Turn == RhythmTurnState.Player;
}

public sealed record RhythmEngineStatus(RhythmRoundPhase Phase, ImmutableArray<RhythmAudioCue> Recorded,
    ImmutableArray<RhythmPlannedKey> Pending, RhythmStatusCode Code);

public sealed record RhythmOptions
{
    public double MinimumConfidence { get; init; } = 0.54;
    public double CooldownSeconds { get; init; } = 0.12;
    public double CompensationSeconds { get; init; }
    public double MaximumRoundSeconds { get; init; } = 60;
    public double LateToleranceSeconds { get; init; } = 0.09;
}

public sealed record RhythmSessionSnapshot(RhythmEngineStatus Engine, RhythmVisionFrame Vision, RhythmTurnState Turn,
    double? HostStartSeconds, double ClockSeconds, bool IsTargetForeground, bool InputEnabled,
    RhythmAudioCaptureMode AudioMode, int CompletedRounds, int DispatchedKeyCount,
    ImmutableArray<RhythmAudioCue> RecentCues) : AutomationTelemetry;

public interface IRhythmCueDetector
{
    int SampleRate { get; }
    IReadOnlyList<RhythmAudioCue> Push(ReadOnlySpan<float> samples);
    void Reset();
}

internal interface IRhythmAudioSource : IAsyncDisposable
{
    RhythmCaptureClock Clock { get; }
    RhythmAudioCaptureMode ActiveMode { get; }
    event Action<RhythmAudioCue>? CueDetected;
    event Action<Exception>? Failed;
    Task StartAsync(CancellationToken cancellationToken);
}
