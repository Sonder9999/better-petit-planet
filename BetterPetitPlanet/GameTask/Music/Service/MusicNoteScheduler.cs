using System;
using BetterPetitPlanet.GameTask.Music.Rendering;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Model;

namespace BetterPetitPlanet.GameTask.Music.Service;

/// <summary>Consumes note starts exactly once; owns only successfully submitted keys.</summary>
public sealed class MusicNoteScheduler
{
    private readonly IMusicInputTransport _transport;
    private readonly MusicPlaybackOptions _options;
    private readonly Func<double> _now;
    private sealed record OwnedNote(PerformanceEvent Note, IntPtr Target, MusicInputMode Mode, long LeaseId);
    private sealed record ReleaseAttempt(int Count, double NextMs, bool DeferredByPhysicalHold = false,
        InputLeaseStatus Status = InputLeaseStatus.Held);
    private readonly Dictionary<string, OwnedNote> _held = [];
    private readonly Dictionary<string, ReleaseAttempt> _releases = [];
    private IReadOnlyList<PerformanceEvent> _notes = [];
    public int NextIndex { get; private set; }
    public string[] ActiveKeys { get { ReconcileReceipts(); return _held.Keys.ToArray(); } }
    public MusicHeldInputSnapshot[] CaptureHeldInputs() => _held.Select(p => new MusicHeldInputSnapshot(p.Key,
        p.Value.LeaseId, _releases.TryGetValue(p.Key, out var attempt) ? attempt.Status.ToString() : "Held")).ToArray();
    public void ReconcileReceipts()
    {
        foreach (var pair in _held.ToArray())
        {
            long lease = pair.Value.LeaseId;
            if (lease == 0 || _transport.GetReceipt(lease) is not { Completed: true } receipt || receipt.LeaseId != lease) continue;
            _held.Remove(pair.Key); _releases.Remove(pair.Key);
            _transport.AcknowledgeReceipt(lease);
            Submitted?.Invoke(new(pair.Value.Note, false, lease));
        }
    }
    public string? LastError { get; private set; }
    // Shutdown waits only for bounded native failures. Physical holds remain owned and
    // recover through physical-Up tickets; they must not keep the disposal loop alive.
    public bool HasPendingReleases => _releases.Values.Any(attempt =>
        !attempt.DeferredByPhysicalHold && attempt.Count < _options.ReleaseRetryAttempts);
    public event Action<MusicKeyCommand>? Submitted;
    public event Action<string>? Failed;
    public event Action<string>? ReleaseExhausted;
    public void FreezeAdmission() => _transport.FreezeAdmission();
    public MusicNoteScheduler(IMusicInputTransport transport, MusicPlaybackOptions? options = null,
        Func<double>? monotonicMilliseconds = null)
    {
        _transport = transport;
        _options = options ?? new MusicPlaybackOptions();
        _options.Validate();
        _transport.ConfigureReleasePolicy(_options);
        _now = monotonicMilliseconds ?? (() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
    }

    public void Load(IReadOnlyList<PerformanceEvent> notes)
    {
        ReconcileReceipts();
        if (_held.Count != 0) throw new InvalidOperationException("Release keys before replacing a score.");
        _notes = notes;
        NextIndex = 0;
        LastError = null;
    }

    public void Seek(double positionMs, IntPtr target, MusicInputMode mode, bool restartExhausted = false)
    {
        ReleaseAll(target, mode, restartExhausted);
        NextIndex = 0;
        while (NextIndex < _notes.Count && _notes[NextIndex].TimeMs < positionMs) NextIndex++;
    }

    public void SkipThrough(double positionMs)
    {
        while (NextIndex < _notes.Count && _notes[NextIndex].TimeMs <= positionMs) NextIndex++;
    }

    public void Advance(double positionMs, bool automatic, IntPtr target, MusicInputMode mode)
    {
        ReconcileReceipts();
        var releases = _held.Values.Where(owned => _releases.ContainsKey(owned.Note.Key) ||
                !automatic || owned.Target != target || owned.Mode != mode ||
                owned.Note.TimeMs + owned.Note.DurationMs <= positionMs)
            .Select(owned => new MusicKeyCommand(owned.Note, false, owned.LeaseId)).ToArray();
        Send(releases, target, mode);
        while (NextIndex < _notes.Count && _notes[NextIndex].TimeMs <= positionMs)
        {
            int start = NextIndex;
            int time = _notes[start].TimeMs;
            while (NextIndex < _notes.Count && _notes[NextIndex].TimeMs == time) NextIndex++;
            if (!automatic) continue;
            var notes = _notes.Skip(start).Take(NextIndex - start).ToArray();
            // A scheduler delayed past a complete note never replays that historical note.
            notes = notes.Where(note => note.TimeMs + note.DurationMs > positionMs).ToArray();
            var conflicts = notes.Where(note => _held.TryGetValue(note.Key, out var owned) &&
                (note.Kind == MusicNoteKind.Hold || owned.Note.Kind == MusicNoteKind.Hold)).ToArray();
            foreach (var note in conflicts) ReportFailure($"Lane {note.Key}: overlapping hold ownership.");
            notes = notes.Except(conflicts).ToArray();
            var repeated = notes.Where(note => _held.ContainsKey(note.Key))
                .Select(note => new MusicKeyCommand(_held[note.Key].Note, false, _held[note.Key].LeaseId)).ToArray();
            Send(repeated, target, mode);
            if (_held.Values.Any(owned => owned.Target != target || owned.Mode != mode)) continue;
            Send(notes.Where(note => !_held.ContainsKey(note.Key)).Select(note => new MusicKeyCommand(note, true)).ToArray(), target, mode);
        }
    }

    public void ReleaseAll(IntPtr target, MusicInputMode mode, bool restartExhausted = false)
    {
        ReconcileReceipts();
        if (restartExhausted)
        {
            // An explicit user recovery also renews an expired physical deferral that has not been retried yet.
            foreach (var owned in _held.Values) _transport.RestartRelease(owned.LeaseId);
            foreach (var key in _releases.Where(pair => pair.Value.Count >= _options.ReleaseRetryAttempts)
                         .Select(pair => pair.Key).ToArray())
            {
                _releases[key] = _releases[key] with { Count = 0, NextMs = 0, Status = InputLeaseStatus.Held };
            }
        }
        Send(_held.Values.Select(owned => new MusicKeyCommand(owned.Note, false, owned.LeaseId)).ToArray(), target, mode);
    }

    public void RetryPendingReleases()
    {
        ReconcileReceipts();
        Send(_releases.Keys.Select(key => new MusicKeyCommand(_held[key].Note, false, _held[key].LeaseId)).ToArray(), IntPtr.Zero, MusicInputMode.Keyboard);
    }

    private bool BeginReleaseAttempt(MusicKeyCommand command)
    {
        if (command.IsDown) return true;
        double now = _now();
        if (_releases.TryGetValue(command.Note.Key, out var previous) &&
            (previous.Count >= _options.ReleaseRetryAttempts || now < previous.NextMs)) return false;
        _releases[command.Note.Key] = new((previous?.Count ?? 0) + 1, now + _options.ReleaseRetryIntervalMs);
        return true;
    }

    private void Send(IReadOnlyList<MusicKeyCommand> commands, IntPtr target, MusicInputMode mode)
    {
        if (commands.Count == 0) return;
        var routed = commands.Where(BeginReleaseAttempt).GroupBy(command => command.IsDown ? (target, mode) :
            (_held[command.Note.Key].Target, _held[command.Note.Key].Mode));
        foreach (var group in routed)
        foreach (var result in Submit(group.ToArray(), group.Key.Item1, group.Key.Item2))
        {
            if (!result.Submitted)
            {
                if (!result.Command.IsDown && result.Receipt is { } receipt)
                {
                    var key = result.Command.Note.Key;
                    var attempt = _releases[key];
                    bool terminal = receipt.Status is InputLeaseStatus.ExhaustedUnresolved or InputLeaseStatus.DeadlineExceededUnresolved or
                        InputLeaseStatus.TargetGoneUnresolved or InputLeaseStatus.RouteUnknown or InputLeaseStatus.StaleLease;
                    _releases[key] = attempt with { Count = terminal ? _options.ReleaseRetryAttempts : receipt.NativeAttempts,
                        DeferredByPhysicalHold = receipt.Status is InputLeaseStatus.DeferredHeld or InputLeaseStatus.DeferredUnknown,
                        Status = receipt.Status };
                }
                if (result.DeferredByPhysicalHold)
                {
                    if (!result.Command.IsDown)
                    {
                        var key = result.Command.Note.Key;
                        var attempt = _releases[key];
                        // A protected or unattempted suffix Up is not a native failure.
                        // Preserve the retry interval, ownership, and original route.
                        _releases[key] = attempt with { Count = result.Receipt?.NativeAttempts ?? Math.Max(0, attempt.Count - 1), DeferredByPhysicalHold = true,
                            Status = result.Receipt?.Status ?? InputLeaseStatus.DeferredHeld };
                    }
                    continue;
                }
                ReportFailure(result.Error ?? "Input submission failed.");
                if (!result.Command.IsDown && result.Receipt == null)
                {
                    var key = result.Command.Note.Key;
                    _releases[key] = _releases[key] with { Status = _releases[key].Count >= _options.ReleaseRetryAttempts
                        ? InputLeaseStatus.ExhaustedUnresolved : InputLeaseStatus.Failed };
                }
                if (!result.Command.IsDown && _releases[result.Command.Note.Key].Count == _options.ReleaseRetryAttempts)
                {
                    ReportFailure($"Release retries exhausted for lane {result.Command.Note.Key} after {_options.ReleaseRetryAttempts} attempts.");
                    ReleaseExhausted?.Invoke(result.Command.Note.Key);
                }
                continue;
            }
            var command = result.Command;
            if (command.IsDown) _held[command.Note.Key] = new(command.Note, group.Key.Item1, group.Key.Item2, result.Receipt?.LeaseId ?? 0);
            else
            {
                if (_held.TryGetValue(command.Note.Key, out var owned) && command.LeaseId != 0 && owned.LeaseId != command.LeaseId) continue;
                _held.Remove(command.Note.Key); _releases.Remove(command.Note.Key);
                if (command.LeaseId != 0) _transport.AcknowledgeReceipt(command.LeaseId);
            }
            Submitted?.Invoke(command);
        }
    }

    private IReadOnlyList<MusicInputResult> Submit(MusicKeyCommand[] commands, IntPtr target, MusicInputMode mode)
    {
        using var diagnostic = MusicOverlayDiagnostics.Measure(MusicOverlayDiagnostics.Metric.SubmitMs);
        try { return _transport.Submit(commands, target, mode); }
        catch (Exception ex) { return commands.Select(command => new MusicInputResult(command, false, ex.Message)).ToArray(); }
    }

    private void ReportFailure(string message)
    {
        LastError = message;
        Failed?.Invoke(message);
    }
}
