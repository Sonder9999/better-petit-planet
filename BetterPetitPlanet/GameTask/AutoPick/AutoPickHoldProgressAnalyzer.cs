using System;
using System.Diagnostics;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoPick;

public readonly record struct HoldProgressSnapshot(
    double YellowRatio,
    double DarkPillRatio,
    double PillPresenceRatio,
    double RightEdgeYellowRatio);

public readonly record struct HoldCompletionDecision(
    bool ShouldRelease,
    string Reason,
    HoldProgressSnapshot Snapshot);

/// <summary>
/// Analyzes the yellow long-press progress bar inside the pickup prompt pill
/// to drive closed-loop key release without fixed-delay overshoot or early cancel.
/// </summary>
public static class AutoPickHoldProgressAnalyzer
{
    // Measured from 1920x1080 in-game capture: yellow fill median HSV=(22, 188, 212),
    // p5-p95 H=[21,23], S=[158,191], V=[203,215] (OpenCV H in [0,180]).
    private static readonly Scalar YellowLower = new(17, 130, 170);
    private static readonly Scalar YellowUpper = new(28, 235, 240);

    // Dark brown prompt pill background inside the same inner ROI.
    private static readonly Scalar DarkLower = new(0, 0, 35);
    private static readonly Scalar DarkUpper = new(180, 85, 75);

    public static HoldProgressSnapshot Evaluate(Mat roiMat)
    {
        if (roiMat == null || roiMat.Empty() || roiMat.Cols < 20 || roiMat.Rows < 10)
        {
            return default;
        }

        // Skip the left keycap (~22%) and vertical margins (~18%) of PetitRoiCalculator ROI
        int x1 = Math.Clamp((int)(roiMat.Cols * 0.22), 0, roiMat.Cols - 2);
        int x2 = Math.Clamp((int)(roiMat.Cols * 0.96), x1 + 1, roiMat.Cols);
        int y1 = Math.Clamp((int)(roiMat.Rows * 0.18), 0, roiMat.Rows - 2);
        int y2 = Math.Clamp((int)(roiMat.Rows * 0.82), y1 + 1, roiMat.Rows);

        using var inner = new Mat(roiMat, new Rect(x1, y1, x2 - x1, y2 - y1));
        using var bgr = new Mat();
        if (inner.Channels() == 4)
        {
            Cv2.CvtColor(inner, bgr, ColorConversionCodes.BGRA2BGR);
        }
        else if (inner.Channels() == 3)
        {
            inner.CopyTo(bgr);
        }
        else
        {
            return default;
        }

        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

        using var yellowMask = new Mat();
        Cv2.InRange(hsv, YellowLower, YellowUpper, yellowMask);

        using var darkMask = new Mat();
        Cv2.InRange(hsv, DarkLower, DarkUpper, darkMask);

        double totalPixels = inner.Rows * inner.Cols;
        if (totalPixels <= 0)
        {
            return default;
        }

        double yellowRatio = Cv2.CountNonZero(yellowMask) / totalPixels;
        double darkRatio = Cv2.CountNonZero(darkMask) / totalPixels;
        double pillPresence = Math.Min(1.0, yellowRatio + darkRatio);

        int rightStart = Math.Clamp((int)(yellowMask.Cols * 0.82), 0, yellowMask.Cols - 1);
        int rightWidth = Math.Max(1, yellowMask.Cols - rightStart);
        using var rightSlice = new Mat(yellowMask, new Rect(rightStart, 0, rightWidth, yellowMask.Rows));
        double rightEdgeYellow = Cv2.CountNonZero(rightSlice) / (double)(rightSlice.Rows * rightSlice.Cols);

        return new HoldProgressSnapshot(yellowRatio, darkRatio, pillPresence, rightEdgeYellow);
    }
}

/// <summary>
/// Per-hold visual state machine: tracks yellow bar fill and triggers release
/// immediately when the 3x3 harvest completes (yellow bar vanishes) or times out.
/// </summary>
public sealed class AutoPickHoldSession
{
    private readonly long _startTimestamp;
    private bool _seenYellowProgress;
    private double _peakYellowRatio;
    private long _fullYellowTimestamp;

    public bool SeenYellowProgress => _seenYellowProgress;
    public double PeakYellowRatio => _peakYellowRatio;

    public AutoPickHoldSession(long? startTimestamp = null)
    {
        _startTimestamp = startTimestamp ?? Stopwatch.GetTimestamp();
    }

    public HoldCompletionDecision EvaluateFrame(
        Mat roiMat,
        int noProgressTimeoutMs = 320,
        int maxHoldDurationMs = 700,
        long? nowTimestamp = null)
    {
        var snapshot = AutoPickHoldProgressAnalyzer.Evaluate(roiMat);
        return EvaluateSnapshot(snapshot, noProgressTimeoutMs, maxHoldDurationMs, nowTimestamp);
    }

    public HoldCompletionDecision EvaluateSnapshot(
        HoldProgressSnapshot snapshot,
        int noProgressTimeoutMs = 320,
        int maxHoldDurationMs = 700,
        long? nowTimestamp = null)
    {
        long now = nowTimestamp ?? Stopwatch.GetTimestamp();
        double elapsedMs = Math.Max(0, (now - _startTimestamp) * 1000.0 / Stopwatch.Frequency);

        if (snapshot.YellowRatio > _peakYellowRatio)
        {
            _peakYellowRatio = snapshot.YellowRatio;
        }

        if (snapshot.YellowRatio >= 0.12)
        {
            _seenYellowProgress = true;
        }

        if (elapsedMs >= maxHoldDurationMs)
        {
            return new HoldCompletionDecision(true, $"达到长按上限({maxHoldDurationMs}ms)", snapshot);
        }

        if (_seenYellowProgress)
        {
            // Falling edge: yellow progress bar vanished right as 3x3 harvest fired
            if (snapshot.YellowRatio < 0.15)
            {
                return new HoldCompletionDecision(
                    true,
                    $"黄条消失触发松手(峰值={_peakYellowRatio * 100:F0}%, 耗时={elapsedMs:F0}ms)",
                    snapshot);
            }

            // Fallback: yellow has filled the right edge of the ROI for >= 80ms
            if (snapshot.YellowRatio >= 0.85 && snapshot.RightEdgeYellowRatio >= 0.90)
            {
                if (_fullYellowTimestamp == 0)
                {
                    _fullYellowTimestamp = now;
                }
                else
                {
                    double fullElapsedMs = (now - _fullYellowTimestamp) * 1000.0 / Stopwatch.Frequency;
                    if (fullElapsedMs >= 80)
                    {
                        return new HoldCompletionDecision(
                            true,
                            $"黄条满格保底松手(占比={snapshot.YellowRatio * 100:F0}%, 耗时={elapsedMs:F0}ms)",
                            snapshot);
                    }
                }
            }
            else
            {
                _fullYellowTimestamp = 0;
            }
        }
        else
        {
            // Prompt disappeared quickly (e.g. non-holdable single drop already picked)
            if (elapsedMs >= 90 && snapshot.PillPresenceRatio < 0.35)
            {
                return new HoldCompletionDecision(
                    true,
                    $"提示已消失提前松手(耗时={elapsedMs:F0}ms)",
                    snapshot);
            }

            // Target does not show a long-press progress bar
            if (elapsedMs >= noProgressTimeoutMs && _peakYellowRatio < 0.08)
            {
                return new HoldCompletionDecision(
                    true,
                    $"未检出黄条进度提前松手(耗时={elapsedMs:F0}ms)",
                    snapshot);
            }
        }

        return new HoldCompletionDecision(false, string.Empty, snapshot);
    }
}
