using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.RhythmGame;

/// <summary>
/// Pure relative-time rhythm state machine: records host demo offsets after T and schedules playback after L.
/// </summary>
public sealed class RhythmEngine
{
    private readonly RhythmOptions _options;
    private readonly List<RhythmAudioCue> _recorded = [];
    private readonly List<RhythmPlannedKey> _pending = [];
    private readonly Dictionary<RhythmCueKind, double> _lastAccepted = [];
    private RhythmRoundPhase _phase;
    private string _message = "等待主持人起始音 T";
    private bool _gate = true;
    private double _hostStart;
    private double _playerStart;
    private double _latest = -1;

    public RhythmEngine(RhythmOptions options)
    {
        if (!double.IsFinite(options.MinimumConfidence) || options.MinimumConfidence is < 0 or > 1 ||
            !double.IsFinite(options.CooldownSeconds) || options.CooldownSeconds is < 0 or > 2 ||
            !double.IsFinite(options.CompensationSeconds) || Math.Abs(options.CompensationSeconds) > 2 ||
            !double.IsFinite(options.MaximumRoundSeconds) || options.MaximumRoundSeconds is < 1 or > 600 ||
            !double.IsFinite(options.LateToleranceSeconds) || options.LateToleranceSeconds is < 0 or > 1)
        {
            throw new ArgumentException("节奏参数超出有效范围。", nameof(options));
        }

        _options = options;
    }

    public RhythmEngineStatus Status => new(_phase, _recorded.ToArray(), _pending.ToArray(), _message);

    public double? HostStartSeconds => _recorded.Count > 0 || _phase == RhythmRoundPhase.Recording ? _hostStart : null;
    public double? PlayerStartSeconds => _phase == RhythmRoundPhase.Replaying ? _playerStart : null;

    public IReadOnlyList<RhythmPlannedKey> Accept(RhythmAudioCue cue)
    {
        if (!_gate || !Enum.IsDefined(cue.Kind) || !double.IsFinite(cue.TimeSeconds) || cue.TimeSeconds < 0 ||
            !double.IsFinite(cue.Confidence) || cue.Confidence < _options.MinimumConfidence || cue.Confidence > 1 ||
            cue.TimeSeconds < _latest)
        {
            return [];
        }

        if (_lastAccepted.TryGetValue(cue.Kind, out var previous) && cue.TimeSeconds - previous < _options.CooldownSeconds)
        {
            return [];
        }

        _latest = cue.TimeSeconds;

        if (cue.Kind == RhythmCueKind.T)
        {
            if (_phase == RhythmRoundPhase.Recording && cue.TimeSeconds - _hostStart < 2.5 && cue.Confidence < 0.66)
                return [];
            if (_phase == RhythmRoundPhase.Replaying && _pending.Count > 0 && cue.TimeSeconds <= _pending[^1].DueSeconds && cue.Confidence < 0.66)
                return [];

            Reset("已识别 T：录制示范音符");
            _latest = _hostStart = cue.TimeSeconds;
            _lastAccepted[cue.Kind] = cue.TimeSeconds;
            _phase = RhythmRoundPhase.Recording;
            return [];
        }

        if (_phase != RhythmRoundPhase.Recording) return [];

        if (cue.TimeSeconds - _hostStart > _options.MaximumRoundSeconds)
        {
            Reset("本轮超时，等待新的 T");
            return [];
        }

        if (cue.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D)
        {
            if (_recorded.Count >= 512)
            {
                Reset("音符数量异常，已停止本轮");
                return [];
            }

            _recorded.Add(cue);
            _lastAccepted[cue.Kind] = cue.TimeSeconds;
            _message = $"已记录 {_recorded.Count} 个示范音符";
            return [];
        }

        if (cue.Kind != RhythmCueKind.L || _recorded.Count == 0) return [];

        _playerStart = cue.TimeSeconds;
        _pending.AddRange(_recorded.Select(note => new RhythmPlannedKey(
            note.Kind,
            _playerStart + (note.TimeSeconds - _hostStart) + _options.CompensationSeconds,
            note.TimeSeconds - _hostStart)));
        _pending.Sort((a, b) => a.DueSeconds.CompareTo(b.DueSeconds));
        _phase = RhythmRoundPhase.Replaying;
        _message = $"已识别 L：按录制偏移回放 ({_pending.Count} 键)";
        return _pending.ToArray();
    }

    /// <summary>
    /// Appends a late-resolved LISTEN-bar note (e.g. from HPSS review or tail-beat latency)
    /// while the engine is already in Replaying phase, scheduling it immediately into _pending.
    /// </summary>
    public bool TryAppendLateNote(RhythmAudioCue cue, out RhythmPlannedKey? plannedKey)
    {
        plannedKey = null;
        if (!_gate || _phase != RhythmRoundPhase.Replaying ||
            cue.Kind is not (RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D) ||
            !double.IsFinite(cue.TimeSeconds) ||
            cue.TimeSeconds < _hostStart || cue.TimeSeconds >= _playerStart ||
            cue.TimeSeconds - _hostStart > _options.MaximumRoundSeconds ||
            !double.IsFinite(cue.Confidence) || cue.Confidence < _options.MinimumConfidence || cue.Confidence > 1 ||
            _recorded.Count >= 512)
        {
            return false;
        }

        if (_recorded.Any(n => Math.Abs(n.TimeSeconds - cue.TimeSeconds) < _options.CooldownSeconds))
        {
            return false;
        }

        _recorded.Add(cue);
        _recorded.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));

        double offset = cue.TimeSeconds - _hostStart;
        plannedKey = new RhythmPlannedKey(
            cue.Kind,
            _playerStart + offset + _options.CompensationSeconds,
            offset);
        _pending.Add(plannedKey);
        _pending.Sort((a, b) => a.DueSeconds.CompareTo(b.DueSeconds));
        _message = $"已动态补录尾音 {cue.Kind}（待回放 {_pending.Count} 键）";
        return true;
    }

    public bool TryInsertRecordedNote(RhythmAudioCue cue)
    {
        if (!_gate || _phase != RhythmRoundPhase.Recording ||
            cue.Kind is not (RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D) ||
            !double.IsFinite(cue.TimeSeconds) || cue.TimeSeconds < _hostStart ||
            cue.TimeSeconds - _hostStart > _options.MaximumRoundSeconds ||
            !double.IsFinite(cue.Confidence) || cue.Confidence < _options.MinimumConfidence || cue.Confidence > 1 ||
            _recorded.Count >= 512)
        {
            return false;
        }

        // Deduplicate any note (same or different kind) within CooldownSeconds to prevent dual-channel double-triggers on the same beat.
        if (_recorded.Any(n => Math.Abs(n.TimeSeconds - cue.TimeSeconds) < _options.CooldownSeconds))
        {
            return false;
        }

        _recorded.Add(cue);
        _recorded.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        if (cue.TimeSeconds > _latest) _latest = cue.TimeSeconds;
        if (!_lastAccepted.TryGetValue(cue.Kind, out var prev) || cue.TimeSeconds > prev)
            _lastAccepted[cue.Kind] = cue.TimeSeconds;
        _message = $"已记录 {_recorded.Count} 个示范音符";
        return true;
    }

    public bool TryReanchorHostStart(double newHostStartSeconds)
    {
        if (!_gate || _phase != RhythmRoundPhase.Recording || !double.IsFinite(newHostStartSeconds) ||
            newHostStartSeconds < 0 || Math.Abs(newHostStartSeconds - _hostStart) > 1.2)
        {
            return false;
        }

        _hostStart = newHostStartSeconds;
        if (_lastAccepted.ContainsKey(RhythmCueKind.T))
            _lastAccepted[RhythmCueKind.T] = newHostStartSeconds;
        return true;
    }

    public IReadOnlyList<RhythmPlannedKey> DrainDue(double nowSeconds, out int droppedExpiredCount, out bool roundCompleted)
    {
        droppedExpiredCount = 0;
        roundCompleted = false;

        if (!double.IsFinite(nowSeconds) || nowSeconds < 0 || !_gate) return [];

        if (_phase == RhythmRoundPhase.Recording && nowSeconds - _hostStart > _options.MaximumRoundSeconds)
        {
            Reset("本轮超时，等待新的 T");
            return [];
        }

        var due = _pending.TakeWhile(key => key.DueSeconds <= nowSeconds).ToArray();
        _pending.RemoveRange(0, due.Length);
        var timely = due.Where(key => nowSeconds - key.DueSeconds <= _options.LateToleranceSeconds).ToArray();
        droppedExpiredCount = due.Length - timely.Length;
        if (droppedExpiredCount > 0)
            _message = $"丢弃 {droppedExpiredCount} 个过期按键";

        if (_phase == RhythmRoundPhase.Replaying && _pending.Count == 0 && due.Length > 0)
        {
            _phase = RhythmRoundPhase.Waiting;
            roundCompleted = true;
            _message = droppedExpiredCount > 0
                ? $"丢弃 {droppedExpiredCount} 个过期按键；本轮结束，等待 T"
                : "本轮回放结束，等待下一轮 T";
        }

        return timely;
    }

    public void Reset(string reason = "等待主持人起始音 T")
    {
        _recorded.Clear();
        _pending.Clear();
        _lastAccepted.Clear();
        _phase = RhythmRoundPhase.Waiting;
        _latest = -1;
        _message = reason;
    }

    public void SetGate(bool allowed)
    {
        if (!allowed && _gate) Reset("场景或前台窗口失效，等待 T");
        _gate = allowed;
    }
}
