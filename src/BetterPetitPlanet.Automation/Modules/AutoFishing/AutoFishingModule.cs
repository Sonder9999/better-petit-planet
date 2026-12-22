using System.Collections.Immutable;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

public sealed partial class AutoFishingModule(IConfigService config, ISceneGuard scene,
    VisionOverrides overrides, YOLOModelManager models, TimeProvider clock,
    FishingPatrolCoordinator? patrol = null) : IAutomationModule, ICommandEvidenceReader
{
    public const string Id = "autoFishing";
    private FishingRun? _run;

    public string ModuleId => Id;
    public string LocalizationKey => "Module.AutoFishing";
    public AutomationCapabilities RequiredCapabilities =>
        AutomationCapabilities.Capture | AutomationCapabilities.Perception | AutomationCapabilities.Input;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene | PerceptionMask.Tool | PerceptionMask.ToolWheel;
    public PerceptionMask DispatchPerception => PerceptionMask.Tool;
    public PerceptionMask OptionalDispatchPerception => PerceptionMask.HighlightPin;
    public bool SupportsStaminaGuard => true;
    public bool ReceivesInterruptions => true;
    public int DefaultCadenceMs => FishingStateMachine.StandardCadenceMs;
    public InputPriority InputPriority => InputPriority.NormalAction;

    public void ObserveSafety(AutomationRunId run, PerceptionSnapshot snapshot)
    {
        if (snapshot is { Status: PerceptionFrameStatus.Valid, CurrentTool: { IsValid: true, Value.HasFishingActionUI: false } } &&
            Volatile.Read(ref _run) is { } active && active.Id == run)
            active.State.ObservePromptLoss(snapshot.FrameSeq);
    }

    public bool ConfirmsSafePhase(PerceptionSnapshot snapshot) =>
        SceneGuard.IsPlayable(snapshot) &&
        CheckToolAndWheel(snapshot, allowEquip: true) == GuardStopReason.None &&
        (FishingObservation.IsRodIdle(snapshot.CurrentTool.Value) || FishingObservation.CanEquip(snapshot.CurrentTool.Value));

    public PerceptionMask GetOptionalPerception(AutomationTickContext context)
    {
        if (context.Interruption != GuardStopReason.None ||
            !SceneGuard.IsPlayable(context.Perception) || context.Perception is not { } scene ||
            CheckToolAndWheel(scene) != GuardStopReason.None || scene.CurrentTool.Value.TabVisible)
            return PerceptionMask.None;

        var state = _run?.State;
        if (state?.NeedsBitePin(context.InputReceipt) == false)
            return PerceptionMask.None;
        return scene.CurrentTool.Value.HasFishingActionUI || state?.HasRodContext == true ||
            state?.Stage is FishingStage.Casting or FishingStage.WaitingBite ? PerceptionMask.HighlightPin : PerceptionMask.None;
    }

    public GuardStopReason CheckCommand(AutomationCommand command, PerceptionSnapshot latest)
    {
        var reason = CheckToolAndWheel(latest);
        if (reason != GuardStopReason.None)
            return reason;

        var settings = config.Config.AutoFishing;
        if (_run?.Patrol is not null)
            settings = settings with { AutoCastEnabled = true, EnableShadowDetection = true };
        var tool = latest.CurrentTool.Value;
        bool critical = command.Priority == InputPriority.CriticalAction;
        bool enabled = command.Kind switch
        {
            AutomationCommandKind.HoldLeft when command.StartsNewWork => settings.AutoCastEnabled && settings.EnableShadowDetection &&
                FishingObservation.IsRodIdle(tool),
            AutomationCommandKind.HoldLeft when command.LeftHoldMs.HasValue =>
                !tool.TabVisible && tool.HasFishingActionUI && (critical ? settings.AutoHookOnBiteEnabled :
                    settings.AutoCastEnabled && _run?.State.Round is { Origin: FishingCastOrigin.Auto, RetractAllowed: true }),
            AutomationCommandKind.MoveCursorRelative or AutomationCommandKind.CommitLeftRelease => settings.AutoCastEnabled && !tool.TabVisible,
            AutomationCommandKind.RenewLease when !critical => settings.AutoCastEnabled,
            _ => !critical || !tool.TabVisible
        };
        return enabled ? GuardStopReason.None : GuardStopReason.InvalidEvidence;
    }

    private sealed record CommandEvidence(CaptureFrameInfo Source, CaptureFrameInfo Frame,
        Signal<FishingButtonObservation> Button, bool VerifiedLine, Signal<AimRingResult> Aim);

    void ICommandEvidenceReader.PrepareCommand(AutomationCommand command, CaptureFrameInfo source, CaptureFrameRef newer)
    {
        if (_run is not { } run) return;
        var vision = run.Vision.Value;
        if (command.LeftHoldMs.HasValue || command.Priority == InputPriority.CriticalAction)
        {
            var button = vision.ReadButton(newer, checkGlow: command.LeftHoldMs.HasValue);
            bool line = NeedsLine(command, run.State.Stage) && button.IsValid && button.Value.HasReelIcon &&
                vision.HasVerifiedReelLine(newer);
            run.Evidence = new(source, newer.Info, button, line, default);
        }
        else
        {
            if (command.Kind == AutomationCommandKind.RenewLease && run.State.IsInAimEntryGrace)
            {
                run.Evidence = new(source, newer.Info, default, false, new Signal<AimRingResult>(SignalStatus.Valid, default));
                return;
            }
            run.Evidence = new(source, newer.Info, default, false, vision.ReadAimRing(newer, allowCachedYolo: true));
        }
    }

    private static bool NeedsLine(AutomationCommand command, FishingStage stage) => !command.LeftHoldMs.HasValue &&
        (command.Kind == AutomationCommandKind.HoldLeft ||
         command.Kind == AutomationCommandKind.AcquireLease && stage != FishingStage.Hooking);

    public GuardStopReason CheckCommand(AutomationCommand command, CaptureFrameInfo source, PerceptionSnapshot latest)
    {
        var reason = CheckCommand(command, latest);
        if (reason != GuardStopReason.None || source == latest.Frame)
            return reason;
        if (command.Kind == AutomationCommandKind.RenewLease && command.Priority != InputPriority.CriticalAction &&
            _run is { } activeRun)
        {
            // During the initial left-hold animation (<450ms) the Tab badge fades out before the aim ring renders,
            // and a newer WGC frame may arrive between PrepareCommand and DispatchCommand. Never release the held cast early.
            if (activeRun.State.IsInAimEntryGrace || latest.CurrentTool.Value.HasFishingActionUI || latest.CurrentTool.Value.TabVisible)
                return GuardStopReason.None;
            if (activeRun.Evidence is { } renewEv && renewEv.Source == source && renewEv.Aim is { IsValid: true, Value.State: not AimRingState.None })
                return GuardStopReason.None;
            return GuardStopReason.InvalidEvidence;
        }
        if (_run is not { } run)
            return GuardStopReason.InvalidEvidence;
        if (command.StartsNewWork)
        {
            // CheckCommand(command, latest) already verified WorldPlayable + closed wheel + IsRodIdle(latest).
            // Allow a 1-2 frame 60fps WGC advance between TickAsync and DispatchCommand so starting a cast
            // does not stall retrying for seconds.
            if (latest.Frame.Generation == source.Generation &&
                latest.Frame.FrameSeq > source.FrameSeq &&
                latest.Frame.FrameSeq - source.FrameSeq <= 2 &&
                clock.GetElapsedTime(source.CapturedTimestamp, latest.Frame.CapturedTimestamp) <= TimeSpan.FromMilliseconds(50))
            {
                return GuardStopReason.None;
            }
            return GuardStopReason.InvalidEvidence;
        }
        if (run.Evidence is not { } evidence || evidence.Source != source)
        {
            // If no newer frame existed yet when PrepareCommand ran at end of TickAsync, a fresh 60fps WGC
            // frame can still arrive before DispatchCommand. Allow aiming steer/release within 50ms when
            // CheckCommand(command, latest) already confirmed WorldPlayable + closed wheel + !TabVisible.
            if (!command.LeftHoldMs.HasValue && command.Priority != InputPriority.CriticalAction &&
                command.Kind is AutomationCommandKind.MoveCursorRelative or AutomationCommandKind.CommitLeftRelease &&
                latest.Frame.Generation == source.Generation &&
                latest.Frame.FrameSeq > source.FrameSeq &&
                latest.Frame.FrameSeq - source.FrameSeq <= 2 &&
                clock.GetElapsedTime(source.CapturedTimestamp, latest.Frame.CapturedTimestamp) <= TimeSpan.FromMilliseconds(50))
            {
                return GuardStopReason.None;
            }
            return GuardStopReason.InvalidEvidence;
        }
        bool fresherOrExact = evidence.Frame.Generation == latest.Frame.Generation &&
            evidence.Frame.FrameSeq >= latest.Frame.FrameSeq;
        bool nearAimFrame = !fresherOrExact && !command.LeftHoldMs.HasValue && command.Priority != InputPriority.CriticalAction &&
            evidence.Frame.Generation == latest.Frame.Generation &&
            latest.Frame.FrameSeq > evidence.Frame.FrameSeq &&
            latest.Frame.FrameSeq - evidence.Frame.FrameSeq <= 2 &&
            clock.GetElapsedTime(evidence.Frame.CapturedTimestamp, latest.Frame.CapturedTimestamp) <= TimeSpan.FromMilliseconds(50);
        if (!fresherOrExact && !nearAimFrame)
            return GuardStopReason.InvalidEvidence;

        var tool = latest.CurrentTool.Value;
        bool critical = command.Priority == InputPriority.CriticalAction;
        bool confirmed;
        if (command.LeftHoldMs.HasValue || critical)
        {
            var button = evidence.Button;
            if (!button.IsValid)
                return GuardStopReason.InvalidEvidence;

            if (command.LeftHoldMs.HasValue)
            {
                var pin = FishingPerception.FindWaterPin(latest.Frame, latest.HighlightPin);
                bool bite = button.Value.HasBiteGlow || pin.HasValue;
                confirmed = !button.Value.HasReelIcon && (critical ? bite : latest.HighlightPin.IsValid && !bite);
            }
            else
            {
                confirmed = button.Value.HasReelIcon && (!NeedsLine(command, run.State.Stage) || evidence.VerifiedLine);
            }
        }
        else
        {
            var aim = evidence.Aim;
            if (!aim.IsValid)
                return GuardStopReason.InvalidEvidence;
            var ring = aim.Value.State;
            confirmed = run.State.Stage == FishingStage.Cancelling
                ? !tool.TabVisible && ring is not (AimRingState.None or AimRingState.InvalidTerrain)
                : command.Kind switch
                {
                    AutomationCommandKind.CommitLeftRelease => ring == AimRingState.SolidLocked,
                    AutomationCommandKind.MoveCursorRelative => ring == AimRingState.DashedNotLocked,
                    AutomationCommandKind.RenewLease => tool.HasFishingActionUI || ring != AimRingState.None,
                    _ => false
                };
        }
        return confirmed ? GuardStopReason.None : GuardStopReason.InvalidEvidence;
    }

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context) => ValueTask.FromResult(Tick(context));

    private AutomationTickResult Tick(AutomationTickContext context)
    {
        var run = Volatile.Read(ref _run);
        if (run is null)
        {
            var mode = config.Config.AutoFishing.PatrolMode;
            run = new(context.Run, clock, FishingControlOptions.FromThresholds(overrides.Current),
                () => new(overrides, models, clock), mode);
            Volatile.Write(ref _run, run);
            if (mode != FishingPatrolMode.Fixed && patrol is not null)
                StartPatrol(run, mode, config.Config.AutoFishing.ContinuousLoop, context.StopToken);
        }
        if (run.Patrol is not null)
            return TickPatrol(run, context);

        var state = run.State;
        var frame = context.Frame;
        var snapshot = context.Perception;
        var before = state.Stage;
        var reason = context.Interruption;
        if (reason == GuardStopReason.None)
            reason = CheckFishingFrame(context, state, frame, snapshot);
        if (reason != GuardStopReason.None)
            return Finish(run, before, state.Interrupt(reason), frame?.Info);

        if (state.ReceiveInput(context.InputReceipt) is { } cleanup)
            return Finish(run, before, cleanup, frame!.Info);
        if (frame!.Info.FrameSeq <= state.LastSequence)
            return state.Observe(new(frame.Info, snapshot!.CurrentTool.Value), config.Config, context.Stamina);

        var settings = config.Config;
        state.ObserveToolOperation(context.Operation);
        if (context.Operation.State == GuardOperationState.Active)
            return Finish(run, before, new(IncompatibleWithGuards: true), frame.Info);
        var observation = FishingObservation.CanEquip(snapshot!.CurrentTool.Value)
            ? new FishingObservation(frame.Info, snapshot.CurrentTool.Value)
            : ReadFishing(run, frame, snapshot, settings, context.Stamina, context.StopToken);
        reason = CheckFishingFrame(context, state, frame, snapshot);
        if (reason != GuardStopReason.None)
            return Finish(run, before, state.Interrupt(reason), frame.Info);
        var decision = state.Observe(observation, settings, context.Stamina, context.PulseReleasedAt);
        return Finish(run, before, decision, frame.Info, observation);
    }

    public void OnRunEnded(AutomationRunId run)
    {
        if (_run is not { } active || active.Id != run)
            return;
        Volatile.Write(ref _run, null);
        active.Patrol?.CancelAndDispose();
        if (active.Vision.IsValueCreated)
            active.Vision.Value.Dispose();
    }

    private GuardStopReason CheckFishingFrame(AutomationTickContext context, FishingStateMachine state,
        CaptureFrameRef? frame, PerceptionSnapshot? snapshot)
    {
        if (frame is null || snapshot?.Frame != frame.Info)
            return GuardStopReason.CaptureUnavailable;
        if (state.Generation is { } generation && generation != frame.Info.Generation)
            return GuardStopReason.WindowChanged;

        var safety = new GuardTickContext(snapshot, context.Window, frame.Info.Generation, clock.GetTimestamp(), false, context.StopToken)
        {
            InputBaselineTimestamp = state.InputBaselineTimestamp
        };
        var reason = scene.CheckWorld(safety, state.IsCritical ? SceneGuard.CriticalMaxAge : SceneGuard.NormalMaxAge);
        return reason != GuardStopReason.None ? reason : CheckToolAndWheel(snapshot, allowEquip: state.Stage is FishingStage.Idle or FishingStage.CheckingStamina);
    }

    private GuardStopReason CheckToolAndWheel(PerceptionSnapshot snapshot, bool allowEquip = false)
    {
        if (snapshot.ToolWheel is not { IsValid: true, Value.State: ToolWheelState.Closed })
            return GuardStopReason.SceneBlocked;
        if (!snapshot.CurrentTool.IsValid)
            return GuardStopReason.InvalidEvidence;
        var tool = snapshot.CurrentTool.Value;
        if (allowEquip && FishingObservation.CanEquip(tool)) return GuardStopReason.None;
        bool activeFishing = _run?.State.Stage is FishingStage.Aiming or FishingStage.Cancelling or FishingStage.Casting
            or FishingStage.WaitingBite or FishingStage.Hooking or FishingStage.Reeling or FishingStage.Settling;
        if ((tool.TabVisible || !activeFishing) && tool.Tool is not (GameTool.Unknown or GameTool.FishingRod))
            return GuardStopReason.InvalidEvidence;
        return GuardStopReason.None;
    }

    private FishingObservation ReadFishing(FishingRun run, CaptureFrameRef frame, PerceptionSnapshot snapshot,
        AppConfig settings, StaminaGuardStatus stamina, CancellationToken stop)
    {
        var tool = snapshot.CurrentTool.Value;
        var state = run.State;
        var observation = new FishingObservation(frame.Info, tool);
        var vision = run.Vision.Value;
        if (state.Stage is FishingStage.Aiming or FishingStage.Cancelling)
        {
            // During the first ~600ms while Tab is still visible (rod-raise animation), StepAiming only
            // renews the hold lease; skip heavy full-res OpenCV ring scans so RenewLease never stalls past 100ms.
            if (state.Stage == FishingStage.Aiming && tool.TabVisible && state.IsInAimEntryGrace)
                return observation with { Aim = new Signal<AimRingResult>(SignalStatus.Valid, default) };

            bool allowCvFallback = state.Stage == FishingStage.Aiming &&
                settings.AutoFishing is { AutoCastEnabled: true, EnableShadowDetection: true };
            var shadows = allowCvFallback || vision.HasFishingYOLO
                ? vision.ReadShadows(frame, clock.GetTimestamp(), stop, fastCadence: state.Stage == FishingStage.Aiming,
                    allowCvFallback: allowCvFallback)
                : null;
            var aim = vision.ReadAimRing(frame, allowCachedYolo: true);
            return observation with { Aim = aim, Shadows = shadows };
        }
        if (tool.TabVisible)
        {
            bool autoCastReady = state.Stage == FishingStage.Idle && observation.RodIdle &&
                settings.AutoFishing is { AutoCastEnabled: true, EnableShadowDetection: true } &&
                (!settings.Stamina.AutoEatEnabled || stamina is { BlocksNewWork: false, Outcome: StaminaOutcome.Ready or StaminaOutcome.Replenished });
            if (autoCastReady || (state.Stage == FishingStage.Idle && vision.HasFishingYOLO && settings.AutoFishing.EnableShadowDetection))
                return observation with
                {
                    Shadows = vision.ReadShadows(frame, clock.GetTimestamp(), stop, fastCadence: false,
                        allowCvFallback: autoCastReady)
                };
            return observation;
        }

        var button = vision.ReadButton(frame, checkGlow: !state.IsCritical);
        observation = observation with { Button = button };
        if (observation.ReelVisible && state.Stage != FishingStage.Hooking)
        {
            bool reeling = state.Stage == FishingStage.Reeling;
            long sampleMs = (long)clock.GetElapsedTime(run.StartedAt, frame.Info.CapturedTimestamp).TotalMilliseconds;
            return observation with { Tension = vision.ReadTension(frame, sampleMs, reeling, reeling && state.LockLineRegion) };
        }
        if (!state.IsCritical && snapshot.HighlightPin.IsValid)
            observation = observation with { WaterPin = FishingPerception.FindWaterPin(frame.Info, snapshot.HighlightPin), PinAvailable = true };
        // Keep YOLO running during cast/wait-bite so live preview always shows bobber, aim ring, and fish shadows.
        if (!state.IsCritical && vision.HasFishingYOLO && settings.AutoFishing.EnableShadowDetection)
            observation = observation with
            {
                Shadows = vision.ReadShadows(frame, clock.GetTimestamp(), stop, fastCadence: false, allowCvFallback: false)
            };
        return observation;
    }

    private static AutomationTickResult Finish(FishingRun run, FishingStage before, AutomationTickResult result,
        CaptureFrameInfo? frame, FishingObservation? observation = null)
    {
        var state = run.State;
        if (run.Vision.IsValueCreated)
        {
            if (state.Reason != GuardStopReason.None || observation is { ReelVisible: false } ||
                (before == FishingStage.Reeling && state.Stage != FishingStage.Reeling))
                run.Vision.Value.ResetReeling();
            // Moving the aim ring while holding LMB does not rotate the 3D camera; keep YOLO predictions alive
            // through Aiming so fish-shadow and aim-ring tracking stay continuous at 30 FPS.
            if (state.Reason != GuardStopReason.None ||
                (before != state.Stage && state.Stage is not (FishingStage.Idle or FishingStage.Aiming)) ||
                result.Command is { Kind: AutomationCommandKind.CommitLeftRelease })
                run.Vision.Value.InvalidateShadowPose();
        }
        var code = state.Reason != GuardStopReason.None ? FishingStatusCode.Blocked : state.Stage switch
        {
            FishingStage.Idle => FishingStatusCode.Observing,
            FishingStage.CheckingStamina => FishingStatusCode.WaitingForStamina,
            FishingStage.Cancelling or FishingStage.Settling => FishingStatusCode.Recovering,
            _ => FishingStatusCode.Working
        };
        var round = state.Round;
        return result with
        {
            InputBaselineTimestamp = state.InputBaselineTimestamp,
            Telemetry = new FishingTelemetry(state.Stage, code, state.Reason, round?.Origin ?? FishingCastOrigin.Unconfirmed,
                round?.Id, frame?.FrameSeq, frame?.Generation, observation?.Tension.Value.Level ?? TensionLevel.None,
                state.TargetShadow != ShadowType.None ? state.TargetShadow :
                    observation?.Shadows?.Candidates.FirstOrDefault().Type ?? ShadowType.None,
                OverlayBoxes(observation))
        };
    }

    private static ImmutableArray<FishingOverlayBox> OverlayBoxes(FishingObservation? observation)
    {
        if (observation is null)
            return [];
        var boxes = ImmutableArray.CreateBuilder<FishingOverlayBox>();
        long sequence = observation.Frame.FrameSeq;
        bool hasYoloAim = false;
        if (observation.Shadows is { } shadows)
        {
            if (shadows.FromYOLO && !shadows.RawDetections.IsDefaultOrEmpty)
            {
                foreach (var det in shadows.RawDetections)
                {
                    switch (det.ClassKey)
                    {
                        case "single_shadow":
                            boxes.Add(new(FishingOverlayKind.Shadow, det.Bounds, shadows.Source.FrameSeq, ShadowType.SingleShadow, det.Confidence));
                            break;
                        case "five_school":
                            boxes.Add(new(FishingOverlayKind.Shadow, det.Bounds, shadows.Source.FrameSeq, ShadowType.FiveFishSchool, det.Confidence));
                            break;
                        case "golden_shadow":
                            boxes.Add(new(FishingOverlayKind.Shadow, det.Bounds, shadows.Source.FrameSeq, ShadowType.GoldenShadow, det.Confidence));
                            break;
                        case "bobber":
                            boxes.Add(new(FishingOverlayKind.Bobber, det.Bounds, shadows.Source.FrameSeq, Confidence: det.Confidence));
                            break;
                        case "aim_ring_solid":
                            hasYoloAim = true;
                            boxes.Add(new(FishingOverlayKind.AimRingSolid, det.Bounds, shadows.Source.FrameSeq, Confidence: det.Confidence, AimState: AimRingState.SolidLocked));
                            break;
                        case "aim_ring_dashed":
                            hasYoloAim = true;
                            boxes.Add(new(FishingOverlayKind.AimRingDashed, det.Bounds, shadows.Source.FrameSeq, Confidence: det.Confidence, AimState: AimRingState.DashedNotLocked));
                            break;
                    }
                }
            }
            else
            {
                foreach (var shadow in shadows.Candidates)
                    boxes.Add(new(FishingOverlayKind.Shadow, shadow.Bounds, shadows.Source.FrameSeq, shadow.Type));
            }
        }
        if (observation.AimVisible && !hasYoloAim)
        {
            var aimKind = observation.Aim.Value.State switch
            {
                AimRingState.SolidLocked => FishingOverlayKind.AimRingSolid,
                AimRingState.DashedNotLocked => FishingOverlayKind.AimRingDashed,
                AimRingState.InvalidTerrain => FishingOverlayKind.AimRingInvalid,
                _ => FishingOverlayKind.AimRing
            };
            boxes.Add(new(aimKind, observation.Aim.Value.Bounds, sequence, Confidence: observation.Aim.Value.Confidence, AimState: observation.Aim.Value.State));
        }
        if (observation.WaterPin is { } pin)
            boxes.Add(new(FishingOverlayKind.WaterHook, pin, sequence));
        if (observation.Tension.Value.PrimaryLine is { } line)
            boxes.Add(new(FishingOverlayKind.Line, line.Bounds, sequence));
        if (!observation.Tension.Value.LockedROI.IsEmpty)
            boxes.Add(new(FishingOverlayKind.LineSearch, observation.Tension.Value.LockedROI, sequence));
        return boxes.ToImmutable();
    }

    private sealed class FishingRun(AutomationRunId id, TimeProvider clock, FishingControlOptions reelOptions,
        Func<FishingPerception> createVision, FishingPatrolMode patrolMode = FishingPatrolMode.Fixed)
    {
        public CommandEvidence? Evidence { get; set; }
        public AutomationRunId Id { get; } = id;
        public FishingPatrolMode PatrolMode { get; } = patrolMode;
        public long StartedAt { get; } = clock.GetTimestamp();
        public FishingStateMachine State { get; } = new(clock, reelOptions);
        public Lazy<FishingPerception> Vision { get; } = new(createVision);
        public PatrolRunState? Patrol { get; set; }
    }
}
