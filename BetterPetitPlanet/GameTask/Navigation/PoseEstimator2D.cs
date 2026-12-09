using System;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Pure-kinematics + locked-camera + M-map hard-anchor 2D pose estimator.
/// Incorporates two-stage sprint modeling (initial burst + cruise steady-state),
/// camera-lock protection against mouse jitter, and pure-forward-only displacement yaw inference.
/// </summary>
public sealed class PoseEstimator2D
{
    private readonly MetricField _metric;
    private MotionCalibrationProfile _cal;

    private double _x;
    private double _y;
    private double _yawDeg;
    private bool _yawKnown;
    private double _sigmaXy = 60.0;
    private double _sigmaYawDeg = 90.0;
    private double _confidence;
    private string _source = "uninitialized";
    private DateTimeOffset _lastUpdateUtc = DateTimeOffset.UtcNow;

    private bool _hasPose;
    private bool _cameraLocked;
    private double _sprintElapsedSec;
    private double _distanceSinceAnchorM;
    private double _anchorX;
    private double _anchorY;
    private double _pureForwardDistanceSinceAnchorM;
    private bool _hadLateralOrReverseSinceAnchor;

    public bool HasPose => _hasPose;
    public bool CameraLocked
    {
        get => _cameraLocked;
        set => _cameraLocked = value;
    }

    public MetricField Metric => _metric;
    public MotionCalibrationProfile Calibration => _cal;

    public PoseEstimator2D(MetricField metric, MotionCalibrationProfile? calibration = null)
    {
        _metric = metric ?? throw new ArgumentNullException(nameof(metric));
        _cal = calibration?.Clone() ?? new MotionCalibrationProfile
        {
            MetersPerPixelX = metric.MetersPerPixelX,
            MetersPerPixelY = metric.MetersPerPixelY
        };
    }

    public void UpdateCalibration(MotionCalibrationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _cal = profile.Clone();
    }

    public void InitializePose(double xPx, double yPx, double yawDeg, bool yawKnown, string source = "init")
    {
        _x = xPx;
        _y = yPx;
        _yawDeg = MetricField.WrapDeg360(yawDeg);
        _yawKnown = yawKnown;
        _sigmaXy = 6.0;
        _sigmaYawDeg = yawKnown ? 6.0 : 90.0;
        _confidence = yawKnown ? 0.95 : 0.75;
        _source = source;
        _hasPose = true;
        _anchorX = xPx;
        _anchorY = yPx;
        _distanceSinceAnchorM = 0.0;
        _pureForwardDistanceSinceAnchorM = 0.0;
        _hadLateralOrReverseSinceAnchor = false;
        _sprintElapsedSec = 0.0;
        _lastUpdateUtc = DateTimeOffset.UtcNow;
    }

    public PlayerPose2D? GetSnapshot()
    {
        if (!_hasPose) return null;
        return new PlayerPose2D(_x, _y, _yawDeg, _yawKnown, _sigmaXy, _sigmaYawDeg, _confidence, _source, _lastUpdateUtc);
    }

    /// <summary>
    /// Integrates WASD movement over <paramref name="dtSec"/> using the calibrated two-stage sprint model.
    /// </summary>
    public void PredictMotion(
        double forwardAxis,
        double rightAxis,
        bool isSprinting,
        bool isSlowWalking,
        double dtSec)
    {
        if (!_hasPose || dtSec <= 0.0 || !double.IsFinite(dtSec))
            return;

        double axisMag = double.Hypot(forwardAxis, rightAxis);
        if (axisMag < 1e-6)
        {
            _sprintElapsedSec = 0.0;
            return;
        }

        double nf = forwardAxis / axisMag;
        double nr = rightAxis / axisMag;

        double speedMps;
        if (isSlowWalking)
        {
            speedMps = _cal.SlowWalkSpeedMps;
            _sprintElapsedSec = 0.0;
        }
        else if (isSprinting)
        {
            speedMps = ComputeTwoStageSprintSpeed(dtSec);
            _sprintElapsedSec += dtSec;
        }
        else
        {
            speedMps = _cal.WalkSpeedMps;
            _sprintElapsedSec = 0.0;
        }

        double stepM = speedMps * dtSec;
        double camForwardM = nf * stepM;
        double camRightM = nr * stepM;

        if (_yawKnown)
        {
            var (eastM, southM) = MetricField.RotateCameraDeltaToNorth(camForwardM, camRightM, _yawDeg);
            var (dxPx, dyPx) = _metric.WorldToPixelsDelta(eastM, southM);
            _x += dxPx;
            _y += dyPx;
        }

        _distanceSinceAnchorM += stepM;
        if (nf > 0.95 && Math.Abs(nr) < 0.05)
        {
            _pureForwardDistanceSinceAnchorM += stepM;
        }
        else
        {
            _hadLateralOrReverseSinceAnchor = true;
        }

        // Pure-kinematics uncertainty growth (in pixels).
        double stepPx = stepM / Math.Max(1e-4, Math.Min(_metric.MetersPerPixelX, _metric.MetersPerPixelY));
        _sigmaXy = Math.Min(300.0, double.Hypot(_sigmaXy, stepPx * 0.14));
        _confidence = Math.Clamp(_confidence * Math.Exp(-dtSec * 0.04), 0.25, 0.99);
        _source = "kinematics";
        _lastUpdateUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Integrates horizontal mouse movement into camera yaw; ignored when <see cref="CameraLocked"/> is true.
    /// </summary>
    public void PredictCameraTurn(double mouseDxPx)
    {
        if (!_hasPose || _cameraLocked || Math.Abs(mouseDxPx) < 1e-6)
            return;

        if (_yawKnown)
        {
            _yawDeg = MetricField.WrapDeg360(_yawDeg + mouseDxPx * _cal.DegPerPx);
            _sigmaYawDeg = Math.Min(60.0, double.Hypot(_sigmaYawDeg, Math.Abs(mouseDxPx * _cal.DegPerPx) * 0.08));
        }

        _hadLateralOrReverseSinceAnchor = true;
        _lastUpdateUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Applies a hard M-map player anchor to clear accumulated drift.
    /// Infers heading from displacement ONLY on pure straight-forward segments with no lateral/reverse/turn pollution.
    /// </summary>
    public void ApplyMapAnchor(PlayerArrowDetection anchor, bool allowOnlineSpeedUpdate = false, bool wasSprinting = false)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (anchor.Kind == PlayerDetectionKind.OffscreenArrow)
            return;

        if (!_hasPose)
        {
            InitializePose(anchor.CenterX, anchor.CenterY, anchor.YawDeg, anchor.YawKnown, "map_anchor_init");
            return;
        }

        double realDistM = _metric.WorldDistanceMeters(_anchorX, _anchorY, anchor.CenterX, anchor.CenterY);

        if (anchor.YawKnown)
        {
            _yawDeg = MetricField.WrapDeg360(anchor.YawDeg);
            _yawKnown = true;
            _sigmaYawDeg = 4.5;
        }
        else if (!_hadLateralOrReverseSinceAnchor && _pureForwardDistanceSinceAnchorM >= 1.2 && realDistM >= 0.9)
        {
            // Pure-forward displacement heading inference (never polluted by strafe/reverse/turn).
            double inferredYaw = _metric.BearingWorldDeg(_anchorX, _anchorY, anchor.CenterX, anchor.CenterY);
            if (!_yawKnown)
            {
                _yawDeg = inferredYaw;
                _yawKnown = true;
                _sigmaYawDeg = 12.0;
            }
            else
            {
                double diff = MetricField.ShortestAngleDiffDeg(_yawDeg, inferredYaw);
                if (Math.Abs(diff) <= 30.0)
                {
                    _yawDeg = MetricField.WrapDeg360(_yawDeg + diff * 0.45);
                    _sigmaYawDeg = Math.Min(_sigmaYawDeg, 10.0);
                }
            }
        }

        // Guarded online speed update (clamps sprint ratio <= 1.45x walk speed to avoid burst contamination).
        if (allowOnlineSpeedUpdate && !_hadLateralOrReverseSinceAnchor && _distanceSinceAnchorM >= 2.0 && realDistM >= 1.5)
        {
            double ratio = Math.Clamp(realDistM / _distanceSinceAnchorM, 0.72, 1.35);
            if (!wasSprinting)
            {
                _cal.WalkSpeedMps = Math.Clamp(_cal.WalkSpeedMps * (0.75 + 0.25 * ratio), 1.2, 6.5);
            }
            else
            {
                double updated = _cal.SprintCruiseSpeedMps * (0.8 + 0.2 * ratio);
                double maxAllowed = _cal.WalkSpeedMps * 1.45;
                _cal.SprintCruiseSpeedMps = updated > maxAllowed ? _cal.WalkSpeedMps * 1.20 : Math.Clamp(updated, _cal.WalkSpeedMps, maxAllowed);
            }
        }

        _x = anchor.CenterX;
        _y = anchor.CenterY;
        _anchorX = anchor.CenterX;
        _anchorY = anchor.CenterY;
        _sigmaXy = anchor.Kind == PlayerDetectionKind.OrangeTriangle ? 4.0 : 7.5;
        _confidence = Math.Clamp(anchor.Confidence, 0.55, 0.99);
        _distanceSinceAnchorM = 0.0;
        _pureForwardDistanceSinceAnchorM = 0.0;
        _hadLateralOrReverseSinceAnchor = false;
        _source = "map_anchor";
        _lastUpdateUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Decides whether the agent should briefly open M-map to re-anchor pose.
    /// Does not spam re-probes solely because yaw is unknown.
    /// </summary>
    public bool ShouldReprobeMap(double maxDistanceM = 12.0, double maxSigmaXyPx = 36.0)
    {
        if (!_hasPose) return true;
        return _distanceSinceAnchorM >= maxDistanceM || _sigmaXy >= maxSigmaXyPx;
    }

    private double ComputeTwoStageSprintSpeed(double dtSec)
    {
        double burstRemain = Math.Max(0.0, _cal.SprintBurstSec - _sprintElapsedSec);
        if (burstRemain <= 0.0)
            return _cal.SprintCruiseSpeedMps;

        if (burstRemain >= dtSec)
            return _cal.SprintBurstSpeedMps;

        double cruiseDt = dtSec - burstRemain;
        return (burstRemain * _cal.SprintBurstSpeedMps + cruiseDt * _cal.SprintCruiseSpeedMps) / dtSec;
    }
}
