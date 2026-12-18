using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Recovery;

public enum CollisionState
{
    Free,
    WallStop,
    Slide,
    Stuck,
    Unknown
}

public sealed record CollisionClassifierOptions
{
    public double StartupGraceSeconds { get; init; } = 0.40;
    public double LowForwardRatioThreshold { get; init; } = 0.20;
    public double MinCruiseForwardNormPerSec { get; init; } = 0.015;
    public double MinSlideLateralNormPerSec { get; init; } = 0.012;
    public double MaxFreeLateralNormPerSec { get; init; } = 0.010;
    public int MinLowFlowSamples { get; init; } = 4;
    public int MinSlideSamples { get; init; } = 3;
    public int StuckSampleThreshold { get; init; } = 8;
    public double MaxCumulativeSlideNorm { get; init; } = 0.09;
    public int MaxUnknownConsecutive { get; init; } = 6;
}

public sealed record CollisionAssessment(
    CollisionState State,
    double ForwardRatio,
    double MeanLateralNormPerSec,
    double CumulativeLateralNorm,
    double? CumulativeLateralMeters,
    int ValidBlocks,
    int ConsecutiveLowFlow,
    int ConsecutiveSlide,
    int ConsecutiveUnknown,
    string Evidence)
{
    // Invariant: collision classification never alters camera yaw.
    public double CameraYawDeltaDeg => 0.0;
}

/// <summary>
/// Classifies ground flow telemetry into Free, WallStop, Slide, Stuck, or Unknown (Section 4.4).
/// Never modifies camera yaw under any classification.
/// </summary>
public sealed class CollisionClassifier
{
    private readonly CollisionClassifierOptions _options;
    private readonly Queue<double> _recentLateral = new();
    private double _cruisePeakForward;
    private int _consecutiveLowFlow;
    private int _consecutiveSlide;
    private int _consecutiveUnknown;
    private int _lastLateralSign;
    private double _cumulativeLateralNorm;
    private double _cumulativeLateralMeters;
    private bool _hasCalibratedMeters;

    public double CruisePeakForward => _cruisePeakForward;
    public int FalsePositiveCandidates { get; private set; }

    public CollisionClassifier(CollisionClassifierOptions? options = null)
    {
        _options = options ?? new CollisionClassifierOptions();
    }

    public void Reset()
    {
        _recentLateral.Clear();
        _cruisePeakForward = 0;
        _consecutiveLowFlow = 0;
        _consecutiveSlide = 0;
        _consecutiveUnknown = 0;
        _lastLateralSign = 0;
        _cumulativeLateralNorm = 0;
        _cumulativeLateralMeters = 0;
        _hasCalibratedMeters = false;
    }

    public CollisionAssessment Observe(GroundFlowObservation sample, double elapsedMovingSeconds, bool suppressed = false)
    {
        if (suppressed || sample.IsSuppressed)
        {
            return new CollisionAssessment(
                CollisionState.Unknown, 1.0, 0, _cumulativeLateralNorm,
                _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                sample.ValidBlocks, _consecutiveLowFlow, _consecutiveSlide, _consecutiveUnknown,
                "Suppressed");
        }

        if (elapsedMovingSeconds < _options.StartupGraceSeconds)
        {
            if (sample.IsKnown && sample.ForwardNormPerSec > _cruisePeakForward)
                _cruisePeakForward = sample.ForwardNormPerSec;
            return new CollisionAssessment(
                CollisionState.Unknown, 1.0, 0, _cumulativeLateralNorm,
                _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                sample.ValidBlocks, 0, 0, 0,
                "StartupGrace");
        }

        if (!sample.IsKnown)
        {
            _consecutiveUnknown++;
            return new CollisionAssessment(
                CollisionState.Unknown, 0, 0, _cumulativeLateralNorm,
                _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                sample.ValidBlocks, _consecutiveLowFlow, _consecutiveSlide, _consecutiveUnknown,
                $"Unknown:{sample.Reason}");
        }

        _consecutiveUnknown = 0;
        double fwd = Math.Max(0, sample.ForwardNormPerSec);
        double lat = sample.LateralNormPerSec;
        if (fwd > _cruisePeakForward)
            _cruisePeakForward = fwd;

        double referenceCruise = Math.Max(_cruisePeakForward, _options.MinCruiseForwardNormPerSec);
        double ratio = fwd / referenceCruise;

        bool isLowForward = ratio < _options.LowForwardRatioThreshold || fwd < _options.MinCruiseForwardNormPerSec * 0.25;
        int latSign = Math.Abs(lat) >= _options.MinSlideLateralNormPerSec ? Math.Sign(lat) : 0;

        if (!isLowForward && Math.Abs(lat) <= _options.MaxFreeLateralNormPerSec)
        {
            if (_consecutiveLowFlow > 0 || _consecutiveSlide > 0)
                FalsePositiveCandidates++;
            _consecutiveLowFlow = 0;
            _consecutiveSlide = 0;
            _lastLateralSign = 0;
            _recentLateral.Clear();
            return new CollisionAssessment(
                CollisionState.Free, ratio, lat, _cumulativeLateralNorm,
                _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                sample.ValidBlocks, 0, 0, 0,
                $"Free:ratio={ratio:F2}");
        }

        if (isLowForward && latSign != 0)
        {
            if (_lastLateralSign == 0 || _lastLateralSign == latSign)
            {
                _consecutiveSlide++;
                _lastLateralSign = latSign;
                _recentLateral.Enqueue(lat);
                if (_recentLateral.Count > Math.Max(_options.MinSlideSamples, 6))
                    _recentLateral.Dequeue();
                _cumulativeLateralNorm += lat * sample.DtSeconds;
                if (sample.LateralMps is double latMps)
                {
                    _hasCalibratedMeters = true;
                    _cumulativeLateralMeters += latMps * sample.DtSeconds;
                }
            }
            else
            {
                _consecutiveSlide = 1;
                _lastLateralSign = latSign;
                _recentLateral.Clear();
                _recentLateral.Enqueue(lat);
            }

            _consecutiveLowFlow++;
            double meanLat = _recentLateral.Count > 0 ? _recentLateral.Average() : lat;

            if (Math.Abs(_cumulativeLateralNorm) >= _options.MaxCumulativeSlideNorm)
            {
                return new CollisionAssessment(
                    CollisionState.Stuck, ratio, meanLat, _cumulativeLateralNorm,
                    _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                    sample.ValidBlocks, _consecutiveLowFlow, _consecutiveSlide, 0,
                    $"Stuck:SlideExceededCorridor={_cumulativeLateralNorm:F4}");
            }

            if (_consecutiveSlide >= _options.MinSlideSamples)
            {
                return new CollisionAssessment(
                    CollisionState.Slide, ratio, meanLat, _cumulativeLateralNorm,
                    _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                    sample.ValidBlocks, _consecutiveLowFlow, _consecutiveSlide, 0,
                    $"Slide:ratio={ratio:F2},lat={meanLat:F4}");
            }
        }
        else if (isLowForward)
        {
            _consecutiveLowFlow++;
            _consecutiveSlide = 0;
            _lastLateralSign = 0;
            _recentLateral.Clear();

            if (_consecutiveLowFlow >= _options.StuckSampleThreshold)
            {
                return new CollisionAssessment(
                    CollisionState.Stuck, ratio, 0, _cumulativeLateralNorm,
                    _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                    sample.ValidBlocks, _consecutiveLowFlow, 0, 0,
                    $"Stuck:LowFlowSamples={_consecutiveLowFlow}");
            }

            if (_consecutiveLowFlow >= _options.MinLowFlowSamples)
            {
                return new CollisionAssessment(
                    CollisionState.WallStop, ratio, 0, _cumulativeLateralNorm,
                    _hasCalibratedMeters ? _cumulativeLateralMeters : null,
                    sample.ValidBlocks, _consecutiveLowFlow, 0, 0,
                    $"WallStop:ratio={ratio:F2},samples={_consecutiveLowFlow}");
            }
        }

        return new CollisionAssessment(
            CollisionState.Free, ratio, lat, _cumulativeLateralNorm,
            _hasCalibratedMeters ? _cumulativeLateralMeters : null,
            sample.ValidBlocks, _consecutiveLowFlow, _consecutiveSlide, 0,
            $"Transient:ratio={ratio:F2}");
    }

    public static MotionEvent BuildContactEvent(long nextSeq, long monoMs, CollisionAssessment assessment)
    {
        double lateralM = assessment.State == CollisionState.Slide && assessment.CumulativeLateralMeters is double m
            ? m
            : 0.0;
        return new MotionEvent(nextSeq, monoMs, MotionEventKind.Contact, KeyMask.None, Dx: 0, ForwardM: 0, LateralM: lateralM, InWorld: true)
        {
            Mode = InputMode.World
        };
    }
}
