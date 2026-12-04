using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask;

public sealed record ShutdownParticipant(string Name, Action<long> RequestStop, Func<Task> Completion);
public sealed record ShutdownParticipantResult(string Name, bool Completed, string? Failure);
public sealed record ShutdownReport(Guid RunId, string Reason, long DeadlineMs, long CapturedMs,
    string Phase, string PersistenceStatus, IReadOnlyList<ShutdownParticipantResult> Participants,
    object Input, object Playback, object Observation, IReadOnlyList<string> Errors)
{
    public string EvidenceLimit => "Native submission is not game consumption. A timed-out wait does not cancel native work; pre-freeze admitted operations may complete late. Old releases are never replayed automatically.";
}

/// <summary>A single cooperative deadline. Delegates must publish snapshots without business locks.</summary>
public sealed class InputShutdownCoordinator
{
    private readonly ShutdownParticipant[] _participants;
    private readonly Func<object> _captureInput;
    private readonly Func<object> _capturePlayback;
    private readonly Func<object> _captureObservation;
    private readonly Func<long, Task> _releaseInputs;
    private readonly Func<long, Task> _stopObservation;
    private readonly IShutdownReportWriter _writer;
    private readonly TaskCompletionSource<ShutdownReport> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Guid _runId = Guid.NewGuid();
    private ShutdownReport? _published;
    private int _started;
    public ShutdownReport? PublishedReport => Volatile.Read(ref _published);

    public InputShutdownCoordinator(IEnumerable<ShutdownParticipant> participants, Func<object> captureInput,
        Func<object> capturePlayback, Func<object> captureObservation, Func<long, Task> releaseInputs,
        Func<long, Task> stopObservation, IShutdownReportWriter writer)
    {
        _participants = participants.ToArray();
        _captureInput = captureInput;
        _capturePlayback = capturePlayback;
        _captureObservation = captureObservation;
        _releaseInputs = releaseInputs;
        _stopObservation = stopObservation;
        _writer = writer;
    }

    public Task<ShutdownReport> Begin(long deadlineMs, string reason)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return _completion.Task;
        var errors = new List<string>();
        long reserve = Math.Min(200, Math.Max(0, (deadlineMs - Environment.TickCount64) / 4));
        long workDeadlineMs = deadlineMs - reserve;
        // These are strictly atomic admission barriers/cancellation requests, never Dispose,
        // synchronous native calls, or acquisitions of locks held by business/native workers.
        foreach (var participant in _participants)
        {
            try { participant.RequestStop(workDeadlineMs); }
            catch (Exception ex) { errors.Add(participant.Name + " RequestStop: " + ex.Message); }
        }
        // Core work begins off the caller; Begin itself cannot accidentally run a cleanup
        // synchronously while a UI Closing event is still on the hook dispatcher.
        Publish(Capture("Closing", "WriteNotStarted", deadlineMs, reason, [], errors));
        _ = Task.Run(() => RunAsync(deadlineMs, workDeadlineMs, reason, errors));
        return _completion.Task;
    }

    private async Task RunAsync(long deadlineMs, long workDeadlineMs, string reason, List<string> errors)
    {
        var results = new List<ShutdownParticipantResult>();
        try
        {
            // Start original-lease cleanup while workers quiesce: a stuck OCR worker must
            // not consume the entire budget before already-known obligations can be tried.
            var release = Task.Run(() => _releaseInputs(workDeadlineMs));
            var waits = _participants.Select(async participant =>
            {
                try
                {
                    await WaitUntilAsync(participant.Completion(), workDeadlineMs).ConfigureAwait(false);
                    return new ShutdownParticipantResult(participant.Name, true, null);
                }
                catch (Exception ex) { return new ShutdownParticipantResult(participant.Name, false, ex.GetType().Name + ": " + ex.Message); }
            }).ToArray();
            results.AddRange(await Task.WhenAll(waits).ConfigureAwait(false));
            try { await WaitUntilAsync(release, workDeadlineMs).ConfigureAwait(false); }
            catch (Exception ex) { errors.Add("Input cleanup: " + ex.GetType().Name + ": " + ex.Message); }

            var beforeUnhook = Capture("BeforeObserverStop", "WriteRequested", deadlineMs, reason, results, errors);
            Publish(beforeUnhook);
            bool persisted = await PersistAsync(beforeUnhook, deadlineMs, errors).ConfigureAwait(false);
            Publish(beforeUnhook with { PersistenceStatus = persisted ? "PersistedBeforeObserverStop" : "PersistenceFailed", Errors = errors.ToArray() });

            try
            {
                // Even when the cooperative deadline has elapsed, request observer shutdown.
                // The observer implementation may publish an unfinished native unhook.
                var stop = Task.Run(() => _stopObservation(deadlineMs));
                await WaitUntilAsync(stop, deadlineMs).ConfigureAwait(false);
            }
            catch (Exception ex) { errors.Add("Observer shutdown: " + ex.GetType().Name + ": " + ex.Message); }

            var final = Capture("AfterObserverStopAttempt", "WriteRequested", deadlineMs, reason, results, errors);
            Publish(final);
            bool finalPersisted = await PersistAsync(final, deadlineMs, errors).ConfigureAwait(false);
            final = final with
            {
                PersistenceStatus = finalPersisted ? "PersistedFinal" : persisted ? "PersistedBeforeObserverStopOnly; final PersistenceFailed" : "PersistenceFailed",
                Errors = errors.ToArray()
            };
            Publish(final);
            _completion.TrySetResult(final);
        }
        catch (Exception ex)
        {
            errors.Add("Shutdown orchestration: " + ex.GetType().Name + ": " + ex.Message);
            var failed = Capture("OrchestrationFailed", "PersistenceFailed", deadlineMs, reason, results, errors);
            Publish(failed);
            _completion.TrySetResult(failed);
        }
    }

    private ShutdownReport Capture(string phase, string persistence, long deadlineMs, string reason,
        IReadOnlyList<ShutdownParticipantResult> results, List<string> errors)
    {
        object Read(Func<object> source, string name)
        {
            try { return source(); }
            catch (Exception ex) { errors.Add(name + " snapshot: " + ex.Message); return new { SnapshotUnavailable = name, Failure = ex.Message }; }
        }
        var input = Read(_captureInput, "Input");
        var playback = Read(_capturePlayback, "Playback");
        var observation = Read(_captureObservation, "Observation");
        return new(_runId, reason, deadlineMs, Environment.TickCount64, phase, persistence,
            results.ToArray(), input, playback, observation, errors.ToArray());
    }

    private async Task<bool> PersistAsync(ShutdownReport report, long deadlineMs, List<string> errors)
    {
        try
        {
            // The file writer can encounter a non-cancellable filesystem operation. The
            // caller only stops waiting; it never claims the operation itself was canceled.
            await WaitUntilAsync(Task.Run(() => _writer.WriteAsync(report, deadlineMs)), deadlineMs).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) { errors.Add("PersistenceFailed: " + ex.GetType().Name + ": " + ex.Message); return false; }
    }

    private void Publish(ShutdownReport report) => Volatile.Write(ref _published, report);

    public static async Task WaitUntilAsync(Task task, long deadlineMs)
    {
        // Preserve late fault observation even if this caller only has time to take a
        // snapshot. This continuation does not execute cleanup or change any lease.
        _ = task.ContinueWith(static completed => { _ = completed.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (task.IsCompleted) { await task.ConfigureAwait(false); return; }
        long remaining = deadlineMs - Environment.TickCount64;
        if (remaining <= 0) throw new TimeoutException("Cooperative shutdown deadline elapsed; underlying work may still be in flight.");
        await task.WaitAsync(TimeSpan.FromMilliseconds(remaining)).ConfigureAwait(false);
    }
}
