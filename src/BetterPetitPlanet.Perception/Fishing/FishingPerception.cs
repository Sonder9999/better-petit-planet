using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;

namespace BetterPetitPlanet.Perception.Fishing;

/// <summary>Run-owned detectors for private fishing ROIs. Shared tool and pin results come from the perception bus.</summary>
public sealed class FishingPerception(VisionOverrides overrides, YOLOModelManager models, TimeProvider clock) : IDisposable
{
    private const string ModelKey = VisionModelKeys.Fishing;
    private const float AimRingMinConfidence = 0.40f;
    private static readonly TimeSpan StandardModelInterval = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan FastModelInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan PreviewInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ModelMaxAge = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan AimYOLOMaxAge = TimeSpan.FromMilliseconds(150);

    private readonly FishingBiteDetector _bite = new();
    private (CaptureFrameInfo Frame, VisionThresholds Settings, bool Glow, Signal<FishingButtonObservation> Result)? _button;
    private (CaptureFrameInfo Frame, VisionThresholds Settings, TensionResult Result)? _lastTension;
    private readonly FishingTensionDetector _tension = new();
    private readonly RoundLineRegionTracker _line = new();
    private readonly FishingFishMotionTracker _motion = new();
    private readonly FishingShadowDetector _shadows = new();

    private (Task<YOLOObservation?> Task, CancellationTokenSource Stop)? _inference;
    private YOLOObservation? _prediction;
    private bool _yoloConfirmedValid;
    private long _observedModelVersion = -1;
    private long? _lastEnqueued;
    private (CaptureFrameInfo Frame, Rectangle Bounds)? _lastRing;

    public static AnchoredRect TensionSearchROI => FishingRegions.LineBase;
    public bool HasFishingYOLO => models.HasModel(ModelKey);

    private bool ActiveModelSupportsAimRing()
    {
        var active = models.GetActiveModel(ModelKey);
        return active is null ||
            active.SupportsClass(FishingModelClasses.AimRingSolid) ||
            active.SupportsClass(FishingModelClasses.AimRingDashed);
    }

    private void SyncModelVersion()
    {
        long currentVersion = models.GetModelVersion(ModelKey);
        if (_observedModelVersion == currentVersion)
            return;
        _observedModelVersion = currentVersion;
        _yoloConfirmedValid = false;
        InvalidateShadowPose();
    }

    public Signal<FishingButtonObservation> ReadButton(CaptureFrameRef frame, bool checkGlow) =>
        ReadButton(frame, overrides.Current, checkGlow);

    private Signal<FishingButtonObservation> ReadButton(CaptureFrameRef frame, VisionThresholds settings, bool checkGlow)
    {
        if (_button is { } cached && cached.Frame == frame.Info && cached.Settings == settings && (cached.Glow || !checkGlow))
            return cached.Result;
        var result = _bite.DetectButton(frame, settings, checkGlow);
        _button = (frame.Info, settings, checkGlow, result);
        return result;
    }

    public static Rectangle? FindWaterPin(CaptureFrameInfo frame, Signal<HighlightPinObservation> signal) =>
        FishingBiteDetector.FindWaterPin(signal, frame.ClientScreenRect.Size);

    public Signal<AimRingResult> ReadAimRing(CaptureFrameRef frame, bool allowCachedYolo = true, bool initial = false)
    {
        SyncModelVersion();
        if (allowCachedYolo && ActiveModelSupportsAimRing() &&
            _prediction is { Status: SignalStatus.Valid } model &&
            model.Frame.Generation == frame.Info.Generation &&
            model.Frame.FrameSeq <= frame.Info.FrameSeq &&
            clock.GetElapsedTime(model.Frame.CapturedTimestamp, clock.GetTimestamp()) is var age &&
            age >= TimeSpan.Zero && age <= AimYOLOMaxAge &&
            TryMapYOLOAimRing(model) is { } yoloRing)
        {
            return Signal<AimRingResult>.Available(yoloRing);
        }

        var previous = _lastRing is { } last && last.Frame.Generation == frame.Info.Generation &&
            frame.Info.FrameSeq > last.Frame.FrameSeq &&
            clock.GetElapsedTime(last.Frame.CapturedTimestamp, frame.Info.CapturedTimestamp) <= AimYOLOMaxAge
            ? last.Bounds : Rectangle.Empty;
        var result = FishingAimRingDetector.Detect(frame, overrides.Current, initial, previous);
        _lastRing = result is { IsValid: true, Value.State: AimRingState.SolidLocked or AimRingState.DashedNotLocked }
            ? (frame.Info, result.Value.Bounds) : null;
        return result;
    }

    public Signal<TensionResult> ReadTension(CaptureFrameRef frame, long nowMs, bool trackMotion, bool lockRegion)
    {
        var settings = overrides.Current;
        if (_lastTension is { } cached)
        {
            if (cached.Settings != settings)
                ResetReeling();
            else if (cached.Frame == frame.Info)
                return Signal<TensionResult>.Available(cached.Result);
        }

        var button = ReadButton(frame, settings, checkGlow: false);
        if (!FishingTensionDetector.HasReelIcon(button))
        {
            ResetReeling();
            return button.IsValid
                ? Signal<TensionResult>.Available(new TensionResult { Failure = LineDetectionFailure.MissingIcon })
                : Signal<TensionResult>.Unavailable;
        }

        // The lock supplements strict red. Never crop away a moving line during reacquisition.
        if (frame.CaptureROI(FishingRegions.LineBase) is not { } sample)
        {
            ResetReeling();
            return Signal<TensionResult>.Unavailable;
        }

        var client = frame.Info.ClientScreenRect.Size;
        var prediction = _line.BeginFrame(frame.Info.Generation, client, nowMs, lockRegion, settings);
        var tension = _tension.Detect(sample, settings, prediction, _line.PreviousLevel, _line.LockedROI, trackMotion);
        _line.Observe(nowMs, sample.SourceROI, FishingRegions.LengthScale(client), tension, lockRegion, settings);
        var (velocity, stalled) = _motion.Update(frame, nowMs, tension.MotionLine, settings);
        tension = tension with
        {
            LockedROI = _line.LockedROI, FishVel1080PerSec = velocity, IsFishStalled = stalled,
            HasMotionEvidence = _motion.HasMotionEvidence
        };
        _lastTension = (frame.Info, settings, tension);
        return Signal<TensionResult>.Available(tension);
    }

    // Dispatch may inspect a newer frame before its tick. Do not advance or rewind temporal state here.
    public bool HasVerifiedReelLine(CaptureFrameRef frame)
    {
        var settings = overrides.Current;
        return FishingTensionDetector.HasReelIcon(ReadButton(frame, settings, checkGlow: false)) &&
            frame.CaptureROI(FishingRegions.LineBase) is { } sample &&
            _tension.Detect(sample, settings, null, TensionLevel.None, Rectangle.Empty, false).HasLineEvidence;
    }

    public FishingShadowObservation ReadShadows(CaptureFrameRef frame, long now, CancellationToken stop,
        bool fastCadence = false, bool allowCvFallback = true, bool previewOnly = false)
    {
        SyncModelVersion();
        if (_inference is { Task.IsCompleted: true } finished)
        {
            _inference = null;
            using (finished.Stop)
            {
                if (!finished.Stop.IsCancellationRequested)
                {
                    _prediction = finished.Task.GetAwaiter().GetResult();
                    if (_prediction is { Status: SignalStatus.Valid })
                        _yoloConfirmedValid = true;
                }
            }
        }
        var interval = previewOnly ? PreviewInterval : fastCadence ? FastModelInterval : StandardModelInterval;
        bool hasModel = models.HasModel(ModelKey);
        if (_inference is null && hasModel && (_lastEnqueued is not { } last || clock.GetElapsedTime(last, now) >= interval))
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var pinned = frame.Retain();
            _lastEnqueued = now;
            _inference = (Task.Run(() => InferAsync(pinned, cancellation.Token)), cancellation);
        }

        if (_prediction is { Status: SignalStatus.Valid } model && model.Frame.Generation == frame.Info.Generation &&
            model.Frame.FrameSeq <= frame.Info.FrameSeq && clock.GetElapsedTime(model.Frame.CapturedTimestamp, now) is var age &&
            age >= TimeSpan.Zero && age <= ModelMaxAge)
        {
            // When the YOLO fishing model is healthy, trust its output even when 0 shadows are found
            // so green grass/rocks never fall through to the classical dark-blob detector.
            return new(model.Frame, MapShadows(model), 0, MapAllDetections(model), FromYOLO: true);
        }

        // When a YOLO fishing model is available and actively loading/inferring (or already confirmed healthy),
        // never fall through to classical OpenCV dark-blob detection (which false-triggers on snow shadows/banks
        // during the ~1s DirectML warmup before the first YOLO result arrives).
        if ((hasModel && (_yoloConfirmedValid || _inference is not null)) || !allowCvFallback)
            return new(frame.Info, [], 0, [], FromYOLO: false);

        return _shadows.Detect(frame, overrides.Current);
    }

    private async Task<YOLOObservation?> InferAsync(CaptureFrameRef frame, CancellationToken stop)
    {
        try
        {
            CaptureFrame? image;
            using (frame)
            {
                stop.ThrowIfCancellationRequested();
                var size = frame.Info.ClientScreenRect.Size;
                int maxInputDim = Math.Clamp(models.GetActiveInputMaxDimension(ModelKey, 960), 320, 1920);
                double scale = Math.Min(1, (double)maxInputDim / Math.Max(size.Width, size.Height));
                image = frame.CaptureROI(new Rectangle(Point.Empty, size),
                    new Size(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale))));
            }
            return image is null ? null : await models.DetectLatestAsync(ModelKey, image, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("FishingShadowInferenceFailed ErrorType={0}", error.GetType().Name);
            return null;
        }
    }

    private static List<ShadowCandidate> MapShadows(YOLOObservation shadows)
    {
        var client = shadows.Frame.ClientScreenRect.Size;
        var water = CoordinateMapper.ToClientPixels(FishingRegions.WaterShadow, client);
        var candidates = new List<ShadowCandidate>();
        foreach (var box in shadows.Detections)
        {
            var type = box.ClassKey switch
            {
                FishingModelClasses.SingleShadow => ShadowType.SingleShadow,
                FishingModelClasses.FiveSchool => ShadowType.FiveFishSchool,
                FishingModelClasses.GoldenShadow => ShadowType.GoldenShadow,
                _ => ShadowType.None
            };
            var rect = Rectangle.Round(box.ClientBounds);
            int x = rect.X + rect.Width / 2, y = rect.Y + rect.Height / 2;
            if (type != ShadowType.None && water.Contains(x, y))
                candidates.Add(new(type, VisionPixels.ToClientPoint(x, y, client), box.Confidence, rect));
        }
        return candidates;
    }

    private static ImmutableArray<FishingYOLODetection> MapAllDetections(YOLOObservation observation)
    {
        if (observation.Detections.IsDefaultOrEmpty)
            return [];
        var list = ImmutableArray.CreateBuilder<FishingYOLODetection>(observation.Detections.Length);
        foreach (var box in observation.Detections)
            list.Add(new(box.ClassKey, box.Confidence, Rectangle.Round(box.ClientBounds)));
        return list.MoveToImmutable();
    }

    private static AimRingResult? TryMapYOLOAimRing(YOLOObservation observation)
    {
        YOLODetection? bestSolid = null;
        YOLODetection? bestDashed = null;
        foreach (var box in observation.Detections)
        {
            if (box.Confidence < AimRingMinConfidence)
                continue;
            if (box.ClassKey == FishingModelClasses.AimRingSolid && (bestSolid is null || box.Confidence > bestSolid.Value.Confidence))
                bestSolid = box;
            else if (box.ClassKey == FishingModelClasses.AimRingDashed && (bestDashed is null || box.Confidence > bestDashed.Value.Confidence))
                bestDashed = box;
        }

        if (bestSolid is { } solid && (bestDashed is null || solid.Confidence >= bestDashed.Value.Confidence - 0.05f))
            return ToAimRing(solid, AimRingState.SolidLocked, observation.Frame.ClientScreenRect.Size);
        if (bestDashed is { } dashed)
            return ToAimRing(dashed, AimRingState.DashedNotLocked, observation.Frame.ClientScreenRect.Size);
        return null;

        static AimRingResult ToAimRing(YOLODetection box, AimRingState state, Size client)
        {
            var rect = Rectangle.Round(box.ClientBounds);
            var center = VisionPixels.ToClientPoint(rect.X + rect.Width / 2.0, rect.Y + rect.Height / 2.0, client);
            return new(state, rect, center, box.Confidence);
        }
    }

    public void InvalidateShadowPose()
    {
        _lastRing = null;
        _prediction = null;
        _inference?.Stop.Cancel();
    }

    public void ResetReeling()
    {
        _lastTension = null;
        _motion.Reset();
        _line.Reset();
    }

    public void Dispose()
    {
        InvalidateShadowPose();
        if (_inference is { } active)
        {
            _ = active.Task.ContinueWith(_ => active.Stop.Dispose(),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _inference = null;
        }
        _motion.Dispose();
        _shadows.Dispose();
        _tension.Dispose();
        _bite.Dispose();
    }
}
