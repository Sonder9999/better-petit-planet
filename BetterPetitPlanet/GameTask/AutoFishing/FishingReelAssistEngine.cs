using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Deterministic state machine for Part 1 (Rod detection + Auto-Equip + Bite Hook + Normal/Fast Reeling).
/// Driven purely by FishingFrameObservation and timestamp so it runs identically in live capture and video tests.
/// </summary>
public sealed class FishingReelAssistEngine
{
    private const int NormalIntervalMs = 33;
    private const int FastIntervalMs = 8;

    private FishingControlOptions _options;
    private readonly FishingTensionController _tensionController;

    private FishingAssistStage _stage = FishingAssistStage.Idle;
    private long _stageEnteredMs;
    private int _completedRounds;
    private int _emptyHandStreak;
    private long? _lastTabTapMs;
    private long? _hookSentMs;
    private long? _reelIconAbsentSinceMs;
    private bool _biteConsumed;
    private int _currentIntervalMs = NormalIntervalMs;

    public FishingReelAssistEngine(FishingControlOptions? options = null)
    {
        _options = options ?? new FishingControlOptions();
        _tensionController = new FishingTensionController(_options);
    }

    public FishingControlOptions Options
    {
        get => _options;
        set
        {
            _options = value ?? new FishingControlOptions();
            _tensionController.Options = _options;
        }
    }

    public FishingAssistStage Stage => _stage;
    public TensionPhase TensionPhase => _tensionController.Phase;
    public bool IsHoldingReel => _tensionController.IsHolding;
    public int CompletedRounds => _completedRounds;

    public IReadOnlyList<FishingActionCommand> Reset()
    {
        var cmds = new List<FishingActionCommand>();
        cmds.AddRange(_tensionController.Reset());
        if (_currentIntervalMs != NormalIntervalMs)
        {
            _currentIntervalMs = NormalIntervalMs;
            cmds.Add(new FishingSetIntervalCommand(NormalIntervalMs));
        }
        _stage = FishingAssistStage.Idle;
        _stageEnteredMs = 0;
        _emptyHandStreak = 0;
        _lastTabTapMs = null;
        _hookSentMs = null;
        _reelIconAbsentSinceMs = null;
        _biteConsumed = false;
        return cmds;
    }

    public IReadOnlyList<FishingActionCommand> Step(FishingFrameObservation obs)
    {
        var cmds = new List<FishingActionCommand>();
        long nowMs = obs.TimestampMs;

        // Universal fast-path: if side-view reeling icon is active (Tab badge is hidden during reeling),
        // immediately enter Reeling from Idle / WaitingBite / Hooking!
        if (_stage != FishingAssistStage.Reeling &&
            !obs.ToolWheel.IsOpen &&
            !obs.CurrentTool.TabVisible &&
            obs.Tension.IsReelIconPresent)
        {
            EnterStage(FishingAssistStage.Reeling, nowMs, cmds);
            SetInterval(FastIntervalMs, cmds);
            _reelIconAbsentSinceMs = null;
            cmds.AddRange(_tensionController.Step(
                obs.Tension.Level,
                nowMs,
                obs.Tension.IsFishStalled,
                obs.Tension.FishVel1080PerSec,
                obs.Tension.HasLineEvidence));
            return cmds;
        }

        switch (_stage)
        {
            case FishingAssistStage.Idle:
                StepIdle(obs, nowMs, cmds);
                break;

            case FishingAssistStage.EquippingRod:
                StepEquippingRod(obs, nowMs, cmds);
                break;

            case FishingAssistStage.WaitingBite:
                StepWaitingBite(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Hooking:
                StepHooking(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Reeling:
                StepReeling(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Settling:
                StepSettling(obs, nowMs, cmds);
                break;
        }

        return cmds;
    }

    private void StepIdle(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        SetInterval(NormalIntervalMs, cmds);

        // If user opened Tab tool wheel manually or auto-equip is needed
        if (obs.ToolWheel.IsOpen)
        {
            if (_options.AutoEquipRodEnabled)
            {
                EnterStage(FishingAssistStage.EquippingRod, nowMs, cmds);
                TryClickRodSlot(obs, cmds);
            }
            return;
        }

        // Bobber is already in water (tab badge hidden) -> monitor bite at 8ms!
        if (!obs.CurrentTool.TabVisible)
        {
            _emptyHandStreak = 0;
            if (obs.Bite.IsBiting && _options.AutoHookOnBiteEnabled)
            {
                _biteConsumed = true;
                _hookSentMs = nowMs;
                cmds.Add(new FishingMouseClickCommand(45));
                EnterStage(FishingAssistStage.Hooking, nowMs, cmds);
                SetInterval(FastIntervalMs, cmds);
            }
            else
            {
                _biteConsumed = false;
                EnterStage(FishingAssistStage.WaitingBite, nowMs, cmds);
                SetInterval(FastIntervalMs, cmds);
            }
            return;
        }

        // Standing idle with Tab badge visible: check if FishingRod is equipped
        if (obs.CurrentTool.Tool == FishingToolType.FishingRod)
        {
            _emptyHandStreak = 0;
            return;
        }

        if (_options.AutoEquipRodEnabled)
        {
            bool needsEquip = obs.CurrentTool.Tool != FishingToolType.Unknown || ++_emptyHandStreak >= 2;
            if (needsEquip)
            {
                _emptyHandStreak = 0;
                EnterStage(FishingAssistStage.EquippingRod, nowMs, cmds);
                _lastTabTapMs = nowMs;
                cmds.Add(new FishingKeyTapCommand("Tab", 45));
            }
        }
    }

    private void StepEquippingRod(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible && obs.CurrentTool.Tool == FishingToolType.FishingRod)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            return;
        }

        if (obs.ToolWheel.IsOpen)
        {
            if (TryClickRodSlot(obs, cmds))
            {
                EnterStage(FishingAssistStage.Idle, nowMs, cmds);
                return;
            }
        }
        else if (_lastTabTapMs is null || (nowMs - _lastTabTapMs.Value) >= 1200)
        {
            _lastTabTapMs = nowMs;
            cmds.Add(new FishingKeyTapCommand("Tab", 45));
        }

        if ((nowMs - _stageEnteredMs) >= 3500)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
        }
    }

    private static bool TryClickRodSlot(FishingFrameObservation obs, List<FishingActionCommand> cmds)
    {
        var rodSlot = obs.ToolWheel.SafeSlots.FirstOrDefault(s => s.Tool == FishingToolType.FishingRod);
        if (rodSlot?.NormCenter is { } nc)
        {
            cmds.Add(new FishingMouseMoveNormalizedCommand(nc.X, nc.Y));
            cmds.Add(new FishingMouseClickCommand(45));
            return true;
        }
        return false;
    }

    private void StepWaitingBite(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        if (!_biteConsumed && obs.Bite.IsBiting && _options.AutoHookOnBiteEnabled)
        {
            _biteConsumed = true;
            _hookSentMs = nowMs;
            cmds.Add(new FishingMouseClickCommand(45));
            EnterStage(FishingAssistStage.Hooking, nowMs, cmds);
        }
    }

    private void StepHooking(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        // Note: Reeling entry is handled by the universal fast-path at the top of Step().
        if (obs.CurrentTool.TabVisible)
        {
            _completedRounds++;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        long refMs = _hookSentMs ?? _stageEnteredMs;
        if ((nowMs - refMs) >= 1600)
        {
            // Small fish catch animation (no side-view reeling) -> settle
            EnterStage(FishingAssistStage.Settling, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
        }
    }

    private void StepReeling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        bool iconGone = !obs.Tension.IsReelIconPresent;
        bool timedOut = (nowMs - _stageEnteredMs) >= _options.ReelingTimeoutMs;

        if (iconGone)
        {
            _reelIconAbsentSinceMs ??= nowMs;
        }
        else
        {
            _reelIconAbsentSinceMs = null;
        }

        bool finished =
            timedOut ||
            obs.CurrentTool.TabVisible ||
            (!_tensionController.InStartupHold(nowMs) &&
             _reelIconAbsentSinceMs is { } absentSince &&
             (nowMs - absentSince) >= 500);

        if (finished)
        {
            cmds.AddRange(_tensionController.Reset());
            _completedRounds++;
            EnterStage(FishingAssistStage.Settling, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        cmds.AddRange(_tensionController.Step(
            obs.Tension.Level,
            nowMs,
            obs.Tension.IsFishStalled,
            obs.Tension.FishVel1080PerSec,
            obs.Tension.HasLineEvidence));
    }

    private void StepSettling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible || (nowMs - _stageEnteredMs) >= _options.SettlingTimeoutMs)
        {
            _biteConsumed = false;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
        }
    }

    private void EnterStage(FishingAssistStage next, long nowMs, List<FishingActionCommand> cmds)
    {
        if (_stage == FishingAssistStage.Reeling && next != FishingAssistStage.Reeling)
            cmds.AddRange(_tensionController.Reset());
        _stage = next;
        _stageEnteredMs = nowMs;
    }

    private void SetInterval(int intervalMs, List<FishingActionCommand> cmds)
    {
        if (_currentIntervalMs == intervalMs) return;
        _currentIntervalMs = intervalMs;
        cmds.Add(new FishingSetIntervalCommand(intervalMs));
    }
}
