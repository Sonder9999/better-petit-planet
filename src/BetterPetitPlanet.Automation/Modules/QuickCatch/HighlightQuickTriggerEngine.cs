using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.QuickCatch;

internal enum QuickCatchAction { None, Catch, SwitchTool }

internal sealed class HighlightQuickTriggerEngine(GameTool tool, HighlightPinKind pin, TimeProvider clock)
{
    private static readonly TimeSpan CatchCooldown = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan SwitchCooldown = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan MissingToolCooldown = TimeSpan.FromSeconds(10);
    private long? _lastCatch;
    private long? _lastSwitch;
    private long? _missingToolUntil;

    public bool HasExpectedTool(PerceptionSnapshot snapshot) =>
        snapshot.CurrentTool.IsValid && snapshot.CurrentTool.Value.Tool == tool;

    public bool HasExpectedPin(PerceptionSnapshot snapshot) =>
        snapshot.HighlightPin is { IsValid: true, Value.Matches.IsDefaultOrEmpty: false } highlight &&
        highlight.Value.Matches.Any(match => match.Kind == pin);

    public QuickCatchAction Evaluate(PerceptionSnapshot snapshot, bool autoSwitch, long now)
    {
        if (!SceneGuard.IsPlayable(snapshot) || !snapshot.CurrentTool.IsValid || !HasExpectedPin(snapshot))
            return QuickCatchAction.None;

        if (HasExpectedTool(snapshot))
            return IsCoolingDown(_lastCatch, now, CatchCooldown) ? QuickCatchAction.None : QuickCatchAction.Catch;
        if (!autoSwitch || IsCoolingDown(_lastSwitch, now, SwitchCooldown) ||
            IsCoolingDown(_missingToolUntil, now, MissingToolCooldown))
            return QuickCatchAction.None;

        _lastSwitch = now;
        return QuickCatchAction.SwitchTool;
    }

    public void RecordCatch(long timestamp) => _lastCatch = timestamp;
    public void RecordToolMissing(long timestamp) => _missingToolUntil = timestamp;

    public void Reset()
    {
        _lastCatch = null;
        _lastSwitch = null;
        _missingToolUntil = null;
    }

    private bool IsCoolingDown(long? previous, long now, TimeSpan duration) =>
        previous is { } last && clock.GetElapsedTime(last, now) < duration;
}
