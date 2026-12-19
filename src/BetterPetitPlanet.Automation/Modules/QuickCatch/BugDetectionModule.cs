using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.QuickCatch;

public sealed record BugDetectionTelemetry(CaptureFrameInfo Frame, ImmutableArray<HighlightPinMatch> Matches) : AutomationTelemetry;

/// <summary>
/// Pure visual detection preview module for world bug highlight pins (no keyboard/mouse automation).
/// </summary>
public sealed class BugDetectionModule : IAutomationModule
{
    public const string Id = "bug-detection";

    public string ModuleId => Id;
    public string LocalizationKey => "Module.BugDetection";
    public AutomationCapabilities RequiredCapabilities =>
        AutomationCapabilities.Capture | AutomationCapabilities.Perception;
    public bool SupportsStaminaGuard => false;
    public bool ReceivesInterruptions => false;
    public int DefaultCadenceMs => 80;
    public InputPriority InputPriority => InputPriority.Background;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene;

    public PerceptionMask GetOptionalPerception(AutomationTickContext context) =>
        SceneGuard.IsPlayable(context.Perception) ? PerceptionMask.HighlightPin : PerceptionMask.None;

    public bool ConfirmsSafePhase(PerceptionSnapshot snapshot) => SceneGuard.IsPlayable(snapshot);

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context)
    {
        var frameInfo = context.Frame?.Info ?? default;
        if (context.Perception is not { } snapshot || !SceneGuard.IsPlayable(snapshot) ||
            !snapshot.HighlightPin.IsValid || snapshot.HighlightPin.Value.Matches.IsDefaultOrEmpty)
        {
            return ValueTask.FromResult(new AutomationTickResult
            {
                Telemetry = new BugDetectionTelemetry(frameInfo, [])
            });
        }

        var bugs = snapshot.HighlightPin.Value.Matches
            .Where(match => match.Kind == HighlightPinKind.Bug)
            .ToImmutableArray();

        return ValueTask.FromResult(new AutomationTickResult
        {
            Telemetry = new BugDetectionTelemetry(snapshot.Frame, bugs)
        });
    }

    public void OnRunEnded(AutomationRunId run) { }
}
