using System.Diagnostics;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Perception;

public sealed class PerceptionBus : IPerceptionBus
{
    private readonly ICaptureHub _capture;
    private readonly IPerceptionDetectors _detectors;
    private readonly object _gate = new();
    private readonly HashSet<FrameEntry> _retiringFastReads = [];
    private readonly LatestVisionWorker _highlightWorker = new();
    private readonly LatestVisionWorker _dialogWorker = new();
    private readonly LatestVisionWorker _collectibleWorker = new();
    private FrameEntry? _current;

    public PerceptionBus(ICaptureHub capture, IConfigService config, AppPathResolver paths,
        VisionOverrides overrides, IOCREngine ocr)
        : this(capture, new PerceptionDetectors(config, paths, overrides, ocr)) { }

    internal PerceptionBus(ICaptureHub capture, IPerceptionDetectors detectors)
    {
        _capture = capture;
        _detectors = detectors;
    }

    public async ValueTask<PerceptionSnapshot?> GetLatestSnapshotAsync(
        long afterFrameSeq, PerceptionMask mask, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValueTask<PerceptionSnapshot> pending;
        using (var frame = _capture.TryAcquireLatestFrame(afterFrameSeq))
        {
            if (frame is null)
                return null;
            pending = GetSnapshotAsync(frame, mask, cancellationToken);
        }
        return await pending.ConfigureAwait(false);
    }

    public async ValueTask<PerceptionSnapshot> GetSnapshotAsync(
        CaptureFrameRef frame, PerceptionMask mask, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = frame.Info;
        Task<Signal<SceneObservation>>? scene = null;
        Task<Signal<CurrentToolObservation>>? tool = null;
        Task<Signal<ToolWheelObservation>>? wheel = null;
        Task<Signal<StaminaWarningObservation>>? stamina = null;
        Task<Signal<SprintObservation>>? sprint = null;
        Task<Signal<JumpPromptObservation>>? jump = null;
        Task<Signal<HighlightPinObservation>>? pin = null;
        Task<Signal<CollectiblePopupObservation>>? popup = null;
        Task<Signal<DialogObservation>>? dialog = null;

        lock (_gate)
        {
            if (info.Generation != _capture.CurrentGeneration)
                return new(info, PerceptionFrameStatus.CaptureInvalid);

            if (_current?.Info.FrameSeq != info.FrameSeq)
            {
                if (_current is { } previous)
                {
                    if (info.FrameSeq < previous.Info.FrameSeq ||
                        (previous.PendingFastReads > 0 && _retiringFastReads.Count >= 2))
                        return new(info, PerceptionFrameStatus.Retired);
                    if (previous.PendingFastReads > 0)
                        _retiringFastReads.Add(previous);
                }

                _current = new FrameEntry(info, _detectors.GetProfile());
            }

            var entry = _current;
            if (entry.Info != info)
                return new(info, PerceptionFrameStatus.CaptureInvalid);

            if ((mask & (PerceptionMask.ToolWheel | PerceptionMask.Scene | PerceptionMask.Dialog)) != 0)
            {
                wheel = entry.Wheel ??= Start(entry, frame, PerceptionMask.ToolWheel, _detectors.DetectToolWheel);
                if ((mask & (PerceptionMask.Scene | PerceptionMask.Dialog)) != 0)
                    scene = entry.Scene ??= StartDependent(entry, frame, PerceptionMask.Scene, wheel, _detectors.DetectScene);
            }
            if (mask.HasFlag(PerceptionMask.Tool))
                tool = entry.Tool ??= Start(entry, frame, PerceptionMask.Tool, _detectors.DetectTool);
            else if (mask.HasFlag(PerceptionMask.ToolPrompt))
                tool = entry.Tool ?? (entry.ToolPrompt ??= Start(entry, frame, PerceptionMask.ToolPrompt, _detectors.DetectToolPrompt));
            if (mask.HasFlag(PerceptionMask.Stamina))
                stamina = entry.Stamina ??= Start(entry, frame, PerceptionMask.Stamina, _detectors.DetectStamina);
            if (mask.HasFlag(PerceptionMask.Sprint))
                sprint = entry.Sprint ??= Start(entry, frame, PerceptionMask.Sprint, _detectors.DetectSprint);
            if (mask.HasFlag(PerceptionMask.Jump))
                jump = entry.Jump ??= Start(entry, frame, PerceptionMask.Jump, _detectors.DetectJump);
            if (mask.HasFlag(PerceptionMask.CollectiblePopup))
                popup = entry.Popup ??= StartOptional(entry, frame, PerceptionMask.CollectiblePopup, _collectibleWorker,
                    view => ValueTask.FromResult(_detectors.PrepareCollectiblePopup(view)));
            if (mask.HasFlag(PerceptionMask.Dialog))
                dialog = entry.Dialog ??= StartOptional<DialogObservation>(entry, frame, PerceptionMask.Dialog, _dialogWorker, async view =>
                {
                    var result = await scene!.ConfigureAwait(false);
                    return result.IsValid ? _detectors.PrepareDialog(view, result.Value) : null;
                });
            if (mask.HasFlag(PerceptionMask.HighlightPin))
                pin = entry.Pin ??= StartOptional(entry, frame, PerceptionMask.HighlightPin, _highlightWorker,
                    view => ValueTask.FromResult(_detectors.PrepareHighlightPin(view)));
        }

        var snapshot = new PerceptionSnapshot(info, PerceptionFrameStatus.Valid,
            await ReadIfRequested(scene, PerceptionMask.Scene).ConfigureAwait(false),
            await ReadIfRequested(tool, mask.HasFlag(PerceptionMask.Tool) ? PerceptionMask.Tool : PerceptionMask.ToolPrompt).ConfigureAwait(false),
            await ReadIfRequested(wheel, PerceptionMask.ToolWheel).ConfigureAwait(false),
            await ReadIfRequested(stamina, PerceptionMask.Stamina).ConfigureAwait(false),
            await ReadIfRequested(sprint, PerceptionMask.Sprint).ConfigureAwait(false),
            await ReadIfRequested(jump, PerceptionMask.Jump).ConfigureAwait(false),
            await ReadIfRequested(pin, PerceptionMask.HighlightPin).ConfigureAwait(false),
            await ReadIfRequested(popup, PerceptionMask.CollectiblePopup).ConfigureAwait(false),
            await ReadIfRequested(dialog, PerceptionMask.Dialog).ConfigureAwait(false));
        return info.Generation == _capture.CurrentGeneration ? snapshot : new(info, PerceptionFrameStatus.CaptureInvalid);

        async ValueTask<Signal<T>> ReadIfRequested<T>(Task<Signal<T>>? signal, PerceptionMask flag) where T : struct =>
            signal is not null && mask.HasFlag(flag)
                ? await signal.WaitAsync(cancellationToken).ConfigureAwait(false)
                : default;
    }

    private Task<Signal<T>> Start<T>(FrameEntry entry, CaptureFrameRef frame, PerceptionMask signal,
        Func<DetectorFrame, Signal<T>> detect) where T : struct =>
        StartWork<T>(entry, frame, signal, view => ValueTask.FromResult(detect(view)));

    private Task<Signal<T>> StartDependent<T, TDependency>(FrameEntry entry, CaptureFrameRef frame, PerceptionMask signal,
        Task<Signal<TDependency>> dependency, Func<DetectorFrame, TDependency, Signal<T>> detect)
        where T : struct where TDependency : struct =>
        StartWork<T>(entry, frame, signal, async view =>
        {
            var result = await dependency.ConfigureAwait(false);
            return result.IsValid && view.Info.Generation == _capture.CurrentGeneration
                ? detect(view, result.Value)
                : Signal<T>.Unavailable;
        });

    private Task<Signal<T>> StartOptional<T>(FrameEntry entry, CaptureFrameRef frame, PerceptionMask signal,
        LatestVisionWorker worker, Func<DetectorFrame, ValueTask<Func<Signal<T>>?>> prepare) where T : struct =>
        StartWork<T>(entry, frame, signal, async view =>
        {
            Func<Signal<T>>? detect;
            using (view)
                detect = await prepare(view).ConfigureAwait(false);

            // The worker queues only CPU copies. Optional inference never consumes a fast admission slot.
            var info = view.Info;
            return await worker.Run(info.FrameSeq,
                () => detect is not null && info.Generation == _capture.CurrentGeneration ? detect() : Signal<T>.Unavailable,
                Signal<T>.Unavailable).ConfigureAwait(false);
        }, countsForAdmission: false);

    private Task<Signal<T>> StartWork<T>(FrameEntry entry, CaptureFrameRef frame, PerceptionMask signal,
        Func<DetectorFrame, ValueTask<Signal<T>>> work, bool countsForAdmission = true) where T : struct
    {
        var view = new DetectorFrame(frame.Retain(), entry.Profile, entry.Reads);
        if (countsForAdmission)
            entry.PendingFastReads++;
        return Task.Run(async () =>
        {
            try
            {
                return entry.Info.Generation == _capture.CurrentGeneration
                    ? await work(view).ConfigureAwait(false)
                    : Signal<T>.Unavailable;
            }
            catch (Exception exception)
            {
                Trace.TraceWarning("PerceptionDetectorFailed Signal={0} FrameSeq={1} Generation={2} ErrorType={3}",
                    signal, entry.Info.FrameSeq, entry.Info.Generation, exception.GetType().Name);
                return Signal<T>.Unavailable;
            }
            finally
            {
                view.Dispose();
                if (countsForAdmission)
                {
                    lock (_gate)
                    {
                        if (--entry.PendingFastReads == 0)
                            _retiringFastReads.Remove(entry);
                    }
                }
            }
        });
    }

    private sealed class FrameEntry(CaptureFrameInfo info, PerceptionProfile profile)
    {
        public CaptureFrameInfo Info { get; } = info;
        public PerceptionProfile Profile { get; } = profile;
        public FrameROICache Reads { get; } = new();
        public int PendingFastReads;
        public Task<Signal<SceneObservation>>? Scene;
        public Task<Signal<CurrentToolObservation>>? Tool;
        public Task<Signal<CurrentToolObservation>>? ToolPrompt;
        public Task<Signal<ToolWheelObservation>>? Wheel;
        public Task<Signal<StaminaWarningObservation>>? Stamina;
        public Task<Signal<SprintObservation>>? Sprint;
        public Task<Signal<JumpPromptObservation>>? Jump;
        public Task<Signal<HighlightPinObservation>>? Pin;
        public Task<Signal<CollectiblePopupObservation>>? Popup;
        public Task<Signal<DialogObservation>>? Dialog;
    }
}
