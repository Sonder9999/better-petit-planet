using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class AutoInstrumentPageViewModel
{
    [RelayCommand]
    private Task PreviousTrackAsync(CancellationToken token) => SwitchTrackAsync(-1, token);

    [RelayCommand]
    private Task NextTrackAsync(CancellationToken token) => SwitchTrackAsync(1, token);

    private async Task SwitchTrackAsync(int delta, CancellationToken token)
    {
        if (VisibleScores.Count == 0)
            return;

        var current = _playingScore ?? SelectedScore;
        int currentIndex = current is null ? -1 : IndexOfScore(VisibleScores, current);
        int nextIndex = PlaybackMode == InstrumentPlaybackMode.Shuffle && VisibleScores.Count > 1
            ? PickRandomIndex(VisibleScores.Count, currentIndex)
            : currentIndex < 0
                ? (delta >= 0 ? 0 : VisibleScores.Count - 1)
                : (currentIndex + delta + VisibleScores.Count) % VisibleScores.Count;

        bool wasActive = IsActive;
        SelectedScore = VisibleScores[nextIndex];
        SeekSeconds = 0;
        if (wasActive)
            await PlaySelectedAsync(token);
    }

    private static int IndexOfScore(IReadOnlyList<PerformanceTimeline> list, PerformanceTimeline target)
    {
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], target) || string.Equals(list[i].FilePath, target.FilePath, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private static int PickRandomIndex(int count, int exclude)
    {
        int raw = Random.Shared.Next(count - (exclude >= 0 ? 1 : 0));
        return exclude >= 0 && raw >= exclude ? raw + 1 : raw;
    }

    [RelayCommand]
    private Task TogglePlaybackAsync(CancellationToken token)
    {
        UpdateSnapshot();
        if (IsPlaying)
            return PausePlaybackAsync();
        if (IsPreparing)
            return StopPlaybackAsync();
        return PlayAsync(token);
    }

    [RelayCommand]
    private async Task PlaySelectedAsync(CancellationToken token)
    {
        UpdateSnapshot();
        if (IsActive && SelectedScore is { } score && score != _playingScore)
            await StopPlaybackAsync();
        await PlayAsync(token);
    }

    [RelayCommand]
    private Task PlayAsync(CancellationToken token) => RunAsync(async stop =>
    {
        UpdateSnapshot();
        if (IsActive && _snapshot.Phase == AutoInstrumentPlaybackPhase.Paused)
            await timeline.ResumeAsync();
        else if (!IsActive)
        {
            if (SelectedScore is null)
                await LoadLibraryAsync(stop);
            if (SelectedScore is not { } score)
            {
                SetStatus("UI.Instrument.NoScores");
                return;
            }
            double? position = SeekSeconds > 0 ? SeekSeconds * 1000 : null;
            _playingScore = score;
            try { await timeline.StartAsync(score, position, stop); }
            finally { UpdateSnapshot(); }
            return;
        }
        UpdateSnapshot();
    }, cancellationToken: token);

    [RelayCommand]
    private Task PausePlaybackAsync() => PlaybackEditAsync(timeline.PauseAsync);

    [RelayCommand]
    private Task StopPlaybackAsync()
    {
        PlayCommand.Cancel();
        return PlaybackEditAsync(timeline.StopAsync);
    }

    [RelayCommand]
    private void BeginSeek() => _seeking = true;

    [RelayCommand]
    private Task SeekAsync(double seconds)
    {
        _seeking = false;
        return CanSeek ? PlaybackEditAsync(() => timeline.SeekAsync(seconds * 1000, IsPlaying)) : Task.CompletedTask;
    }

    [RelayCommand]
    private Task SeekSectionAsync(SongSectionMarker? section) =>
        section is null ? Task.CompletedTask : SeekAsync(section.TimeMs / 1000.0);

    private Task PlaybackEditAsync(Func<Task> edit) => Lifetime.TrackAsync(EditAsync(edit));

    private async Task EditAsync(Func<Task> edit)
    {
        try { await edit(); }
        catch (Exception error) { ReportFailure("UI.Error.Operation", error); }
        finally { UpdateSnapshot(); }
    }

    protected override void OnPreviewTick() => UpdateSnapshot();

    private void UpdateSnapshot()
    {
        bool wasActive = IsActive;
        _snapshot = timeline.Snapshot;

        if (_snapshot.Phase == AutoInstrumentPlaybackPhase.Completed &&
            _snapshot.SessionId != _completedSessionHandled &&
            !_handlingCompletion &&
            _playingScore is not null)
        {
            _completedSessionHandled = _snapshot.SessionId;
            if (PlaybackMode != InstrumentPlaybackMode.PlayOnce)
                _ = HandlePlaybackCompletedAsync(_playingScore);
        }

        if (!IsActive && _playingScore is not null && !_handlingCompletion)
        {
            _playingScore = null;
            _seeking = false;
        }
        if (!_seeking && (IsActive || wasActive))
            SeekSeconds = IsActive ? Math.Clamp(_snapshot.PositionMs / 1000.0, 0, DurationSeconds) : 0;
        OnPropertiesChanged(nameof(PlaybackStatus), nameof(DetectorStatus), nameof(PlayPauseSymbol),
            nameof(OverlayText), nameof(IsPlaying), nameof(IsPreparing), nameof(IsActive), nameof(CanSeek));
        if (wasActive != IsActive)
            NotifyCurrentScore();
    }

    private async Task HandlePlaybackCompletedAsync(PerformanceTimeline finished)
    {
        _handlingCompletion = true;
        try
        {
            PerformanceTimeline? next = PlaybackMode switch
            {
                InstrumentPlaybackMode.LoopOne => finished,
                InstrumentPlaybackMode.LoopAll when VisibleScores.Count > 0 =>
                    VisibleScores[(IndexOfScore(VisibleScores, finished) + 1) % VisibleScores.Count],
                InstrumentPlaybackMode.Shuffle when VisibleScores.Count > 0 =>
                    VisibleScores[PickRandomIndex(VisibleScores.Count, IndexOfScore(VisibleScores, finished))],
                _ => null
            };
            if (next is null)
                return;

            SelectedScore = next;
            SeekSeconds = 0;
            _playingScore = next;
            await timeline.StartAsync(next, null, Lifetime.Token);
        }
        catch
        {
            // Ignore cancellation on page unload / shutdown.
        }
        finally
        {
            _handlingCompletion = false;
            UpdateSnapshot();
        }
    }
}
