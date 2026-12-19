using System.Diagnostics;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.AutoPick;

public sealed record PickupTelemetry(int AcceptedPickups, string? LastItemName) : AutomationTelemetry;

public sealed class AutoPickModule(IConfigService config, PickupOCR ocr, TimeProvider clock) : IAutomationModule
{
    private bool _armed = true;
    private long? _lastPickup;
    private int _cooldownMs;
    private bool _clustered;
    private bool _smartPickup;
    private Attempt? _holding;
    private long? _releasedAt;
    private int _pickups;
    private string? _lastName;
    private ApprovedPrompt? _approved;
    private Attempt? _attempt;
    private Task<string?>? _nameRead;

    public string ModuleId => "auto-pick";
    public string LocalizationKey => "Module.AutoPick";
    public AutomationCapabilities RequiredCapabilities =>
        AutomationCapabilities.Capture | AutomationCapabilities.Perception | AutomationCapabilities.Input;
    public bool SupportsStaminaGuard => false;
    public bool RequiresCurrentCommandFrame => true;
    public bool ReceivesInterruptions => true;
    public int DefaultCadenceMs => 25;
    public InputPriority InputPriority => InputPriority.NormalAction;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene;

    public bool ConfirmsSafePhase(PerceptionSnapshot snapshot) => SceneGuard.IsPlayable(snapshot);

    public GuardStopReason CheckCommand(AutomationCommand command, PerceptionSnapshot latest) =>
        config.Config is { AutoPick.Enabled: true } settings &&
        (command.Kind == AutomationCommandKind.RenewLease ? _holding : _attempt) is { } attempt &&
        (command.Kind == AutomationCommandKind.RenewLease || attempt.Frame == latest.Frame) &&
        attempt.Profile == Profile(settings)
            ? GuardStopReason.None : GuardStopReason.InvalidEvidence;

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context)
    {
        if (_nameRead is { IsCompletedSuccessfully: true } completed)
        {
            _lastName = completed.Result ?? _lastName;
            _nameRead = null;
        }
        if (_attempt is { } attempt && context.InputReceipt is { Accepted: true } receipt &&
            receipt.FrameSeq == attempt.Frame.FrameSeq)
        {
            _armed = false;
            _lastPickup = receipt.Timestamp;
            _holding = attempt.Session is null ? null : attempt;
            _smartPickup = attempt.Profile.Mode == AutoPickTriggerMode.Smart;
            _clustered = _smartPickup && _holding is not null;
            _releasedAt = null;
            _cooldownMs = attempt.CooldownMs;
            _pickups++;
            if (attempt.ItemName is { } image && _nameRead is null && !context.StopToken.IsCancellationRequested)
                _nameRead = ReadNameAsync(image, attempt.Profile, context.StopToken);
        }
        _attempt = null;

        bool world = SceneGuard.IsPlayable(context.Perception);
        var telemetry = new PickupTelemetry(_pickups, _lastName);
        var idle = new AutomationTickResult(SafeToEat: world) { Telemetry = telemetry };
        var settings = config.Config;
        if (context.Interruption != GuardStopReason.None || !settings.AutoPick.Enabled || !world || context.Frame is not { } frame ||
            frame.Info != context.Perception!.Frame)
        {
            _armed = true;
            _approved = null;
            _smartPickup = _clustered = false;
            return ValueTask.FromResult(_holding is null ? idle : Release(idle, context.NowTimestamp));
        }

        double elapsed = _lastPickup is { } previous ? clock.GetElapsedTime(previous, context.NowTimestamp).TotalMilliseconds :
            double.PositiveInfinity;
        var profile = Profile(settings);
        var thresholds = ocr.Thresholds;
        if (_holding is { Session: { } session } active)
        {
            if (active.Profile != profile || context.PulseReleasedAt.HasValue || context.InputReceipt is { Accepted: false } ||
                frame.Info.Generation != active.Frame.Generation || PickupOCR.ReadPromptRegion(frame) is not { } region ||
                session.ShouldRelease(AutoPickHoldProgressAnalyzer.Evaluate(region, thresholds), elapsed))
                return ValueTask.FromResult(Release(idle, context.PulseReleasedAt ?? context.NowTimestamp));

            return ValueTask.FromResult(idle with
            {
                Command = new(AutomationCommandKind.RenewLease, StartsNewWork: false) { LeaseRequiresFreshEvidence = true }
            });
        }
        if (ocr.ReadVisiblePrompt(frame, settings.GameKeys) is not { } prompt || prompt.Info != frame.Info)
        {
            _armed = true;
            _approved = null;
            return ValueTask.FromResult(idle);
        }

        double sinceRelease = _releasedAt is { } release ? clock.GetElapsedTime(release, context.NowTimestamp).TotalMilliseconds : elapsed;
        if (sinceRelease < _cooldownMs || (!_armed && elapsed < thresholds.Number("pickup.repeatMs", 300, 0, 5000)))
            return ValueTask.FromResult(idle);

        if (_approved is not { } previousPrompt || previousPrompt.Profile != profile ||
            !PickupOCR.IsIdenticalPrompt(previousPrompt.Image, prompt))
        {
            _approved = null;
            if (!ocr.IsAllowedPrompt(prompt, profile.Locale, profile.DeviceId,
                settings.AutoPick.WhitelistKeywords, settings.AutoPick.BlacklistKeywords))
                return ValueTask.FromResult(idle);
        }

        context.StopToken.ThrowIfCancellationRequested();
        _approved = new(prompt, profile);
        var hold = AutoPickHoldSession.ShouldHold(profile.Mode, _smartPickup ? elapsed : double.PositiveInfinity, _clustered, thresholds)
            ? new AutoPickHoldSession(thresholds) : null;
        int tapMs = Math.Clamp(settings.AutoPick.PressDurationMs, 10, 125);
        var name = settings.AutoPick.RecognizeItemNames && _nameRead is null ? ocr.ReadNameRegion(frame) : null;
        _attempt = new(prompt.Info, name, profile, (hold is null ? tapMs : 0) + Math.Clamp(settings.AutoPick.CooldownMs, 0, 5_000), hold);
        return ValueTask.FromResult(idle with
        {
            Command = new(AutomationCommandKind.HoldAction, GameAction.Interact)
            {
                ActionHoldMs = hold?.MaxDurationMs ?? tapMs,
                LeaseRequiresFreshEvidence = hold is not null
            }
        });
    }

    private AutomationTickResult Release(AutomationTickResult result, long timestamp)
    {
        _holding = null;
        _releasedAt = timestamp;
        _approved = null;
        return result with { Command = new(AutomationCommandKind.ReleaseAction, GameAction.Interact, StartsNewWork: false) };
    }

    public void OnRunEnded(AutomationRunId run)
    {
        _armed = true;
        _lastPickup = _releasedAt = null;
        _holding = null;
        _smartPickup = _clustered = false;
        _cooldownMs = _pickups = 0;
        _lastName = null;
        _approved = null;
        _attempt = null;
        _nameRead = null;
    }

    private async Task<string?> ReadNameAsync(CaptureFrame image, OCRProfile profile, CancellationToken stop)
    {
        try { return await ocr.RecognizeNameAsync(image, profile.Locale, profile.DeviceId, stop).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            Trace.TraceWarning("PickupNameReadFailed FrameSeq={0} ErrorType={1}", image.FrameSeq, error.GetType().Name);
            return null;
        }
    }

    private static OCRProfile Profile(AppConfig settings) => new(
        settings.GetActiveClientProfile().ClientLocale ?? "common",
        settings.General.DirectMLDeviceId,
        settings.GameKeys.Interact, settings.AutoPick.TriggerMode,
        FormatWords(settings.AutoPick.WhitelistKeywords),
        FormatWords(settings.AutoPick.BlacklistKeywords));

    private static string FormatWords(string[]? words) => words is null ? "<default>" : string.Join("\0", words);

    private readonly record struct OCRProfile(string Locale, int DeviceId, ushort Interact, AutoPickTriggerMode Mode, string WhitelistKey, string BlacklistKey);
    private sealed record ApprovedPrompt(CaptureFrame Image, OCRProfile Profile);
    private sealed record Attempt(CaptureFrameInfo Frame, CaptureFrame? ItemName, OCRProfile Profile, int CooldownMs, AutoPickHoldSession? Session);
}
