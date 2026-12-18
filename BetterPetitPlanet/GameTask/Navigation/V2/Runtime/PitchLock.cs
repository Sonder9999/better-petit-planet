using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record PitchLockOptions
{
    public ImmutableArray<int> InitialBatches { get; init; } = [12, 16, 16, 20];
    public ImmutableArray<int> VerifyBatches { get; init; } = [20, 20];
    public int MaxTotalSteps { get; init; } = 104;
    public TimeSpan BatchSettle { get; init; } = TimeSpan.FromMilliseconds(600);
    public UvRect StaticTextureRoi { get; init; } = new(0.260, 0.140, 0.736, 0.400);
    public double MinTextureStdDev { get; init; } = 6.0;
    public double MinPhaseResponse { get; init; } = 0.30;
    public double MaxConvergedShiftXNorm { get; init; } = 0.004;
    public double MaxConvergedShiftYNorm { get; init; } = 0.004;
}

public sealed record PitchPhaseShift(
    bool HasTexture,
    double ShiftXNorm,
    double ShiftYNorm,
    double Response);

public sealed record PitchLockResult(
    bool Verified,
    string? FailureReason,
    int TotalStepsSent,
    double LastShiftXNorm,
    double LastShiftYNorm,
    double PhaseResponse,
    string EvidenceId);

/// <summary>
/// Locks the 3D camera to maximum downward pitch using pure vertical mouse steps
/// and static-block phase-correlation convergence verification (Phase 0.1).
/// </summary>
public sealed class PitchLock
{
    private readonly INavInput _input;
    private readonly ICaptureFrameSource _frames;
    private readonly PitchLockOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public PitchLock(
        INavInput input,
        ICaptureFrameSource frames,
        PitchLockOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _options = options ?? new PitchLockOptions();
        _delayAsync = delayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
    }

    public async Task<PitchLockResult> LockAsync(CancellationToken ct)
    {
        if (_input.Mode != InputMode.World)
            return new PitchLockResult(false, "PitchUnverified:NotInWorldMode", 0, 0, 0, 0, "pitch-mode");

        int totalSteps = 0;
        var interval = TimeSpan.FromMilliseconds(_input.Profile.PitchIntervalMs);
        double stepDy = Math.Abs(_input.Profile.StepDyPerHeight);

        // Phase 1: Initial descent batches (12 + 16 + 16 + 20 = 64 steps).
        foreach (int batch in _options.InitialBatches)
        {
            int remaining = _options.MaxTotalSteps - totalSteps;
            int toSend = Math.Min(batch, remaining);
            if (toSend != batch || batch <= 0)
                return new(false, "PitchUnverified:IncompleteBatch", totalSteps, 0, 0, 0, "pitch-initial");
            int sent = await SendVerticalBatchAsync(toSend, stepDy, interval, ct).ConfigureAwait(false);
            totalSteps += sent;
            if (sent != batch)
                return new(false, "PitchUnverified:IncompleteBatch", totalSteps, 0, 0, 0, "pitch-initial");
            await _delayAsync(_options.BatchSettle, ct).ConfigureAwait(false);
        }

        using var initialRef = await _frames.CaptureAsync(ct).ConfigureAwait(false);
        if (initialRef is null)
            return new PitchLockResult(false, "PitchUnverified:CaptureUnavailable", totalSteps, 0, 0, 0, "pitch-null");

        Mat? prevFrame = initialRef.Image.Clone();
        string lastEvidence = initialRef.FrameId;
        double lastDx = 0, lastDy = 0, lastResp = 0;

        try
        {
            // Phase 2: Verification batches (up to 104 steps total) checking phase convergence.
            foreach (int batch in _options.VerifyBatches)
            {
                int remaining = _options.MaxTotalSteps - totalSteps;
                int toSend = Math.Min(batch, remaining);
                if (toSend <= 0) break;

                int sent = await SendVerticalBatchAsync(toSend, stepDy, interval, ct).ConfigureAwait(false);
                totalSteps += sent;
                if (sent != batch)
                    return new(false, "PitchUnverified:IncompleteBatch", totalSteps, lastDx, lastDy, lastResp, lastEvidence);
                await _delayAsync(_options.BatchSettle, ct).ConfigureAwait(false);

                using var current = await _frames.CaptureAsync(ct).ConfigureAwait(false);
                if (current is null)
                    return new PitchLockResult(false, "PitchUnverified:CaptureUnavailable", totalSteps, lastDx, lastDy, lastResp, lastEvidence);

                lastEvidence = current.FrameId;
                var shift = MeasureStaticShift(prevFrame, current.Image, _options.StaticTextureRoi, _options.MinTextureStdDev);
                lastDx = shift.ShiftXNorm;
                lastDy = shift.ShiftYNorm;
                lastResp = shift.Response;
                Serilog.Log.Information("PitchLock verify total={Total} hasTex={HasTex} dx={Dx:F4} dy={Dy:F4} resp={Resp:F3}",
                    totalSteps, shift.HasTexture, lastDx, lastDy, lastResp);

                if (!shift.HasTexture)
                    return new PitchLockResult(false, "PitchUnverified:InsufficientTexture", totalSteps, lastDx, lastDy, lastResp, lastEvidence);

                if (Math.Abs(shift.ShiftXNorm) <= _options.MaxConvergedShiftXNorm &&
                    Math.Abs(shift.ShiftYNorm) <= _options.MaxConvergedShiftYNorm &&
                    shift.Response >= _options.MinPhaseResponse)
                {
                    return new PitchLockResult(true, null, totalSteps, lastDx, lastDy, lastResp, lastEvidence);
                }

                prevFrame.Dispose();
                prevFrame = current.Image.Clone();
            }

            return new PitchLockResult(false, "PitchUnverified:DidNotConverge", totalSteps, lastDx, lastDy, lastResp, lastEvidence);
        }
        finally
        {
            prevFrame?.Dispose();
        }
    }

    private static readonly UvRect ShorelineFallbackRoi = new(0.100, 0.520, 0.900, 0.880);

    public static PitchPhaseShift MeasureStaticShift(Mat previousBgr, Mat currentBgr, UvRect roi, double minTextureStdDev = 6.0)
    {
        var primary = MeasureStaticShiftInRoi(previousBgr, currentBgr, roi, minTextureStdDev);
        if (primary.HasTexture && primary.Response >= 0.45)
            return primary;
        // On ocean-facing coasts, the upper ROI can be dominated by flat or shimmering water;
        // also sample the lower shoreline/ground band and keep whichever has stronger static correlation.
        var fallback = MeasureStaticShiftInRoi(previousBgr, currentBgr, ShorelineFallbackRoi, minTextureStdDev);
        if (!primary.HasTexture) return fallback;
        if (!fallback.HasTexture) return primary;
        return fallback.Response > primary.Response ? fallback : primary;
    }

    private static PitchPhaseShift MeasureStaticShiftInRoi(Mat previousBgr, Mat currentBgr, UvRect roi, double minTextureStdDev)
    {
        if (previousBgr is null || currentBgr is null || previousBgr.Empty() || currentBgr.Empty() ||
            previousBgr.Size() != currentBgr.Size())
            return new PitchPhaseShift(false, 0, 0, 0);

        if (!FrameRoiMath.TryPixelRect(previousBgr.Width, previousBgr.Height, roi, out var rect))
            return new PitchPhaseShift(false, 0, 0, 0);

        // Keep the full vertical extent for large pitch shifts. A local effect (such as
        // animated ocean waves on half the viewport) can lower response in some strips without
        // affecting the highest-coherence static land strips.
        const int blocks = 5;
        if (rect.Width < 2 * blocks || rect.Height < 2) return new(false, 0, 0, 0);
        Span<double> dx = stackalloc double[blocks];
        Span<double> dy = stackalloc double[blocks];
        Span<double> responses = stackalloc double[blocks];
        int count = 0;
        for (int i = 0; i < blocks; i++)
        {
            int left = rect.Width * i / blocks;
            int right = rect.Width * (i + 1) / blocks;
            var strip = new Rect(rect.X + left, rect.Y, right - left, rect.Height);
            var sample = MeasureBlock(previousBgr, currentBgr, strip, minTextureStdDev);
            if (!sample.HasTexture || !double.IsFinite(sample.ShiftXNorm) || !double.IsFinite(sample.ShiftYNorm))
                continue;
            dx[count] = sample.ShiftXNorm;
            dy[count] = sample.ShiftYNorm;
            responses[count++] = sample.Response;
        }
        if (count < 2) return new(false, 0, 0, 0);
        // Sort strips by descending phase response and evaluate the top coherent static strips
        // (up to 3, min 2) so animated surf/water strips do not drown out static shoreline strips.
        for (int i = 0; i < count - 1; i++)
        {
            for (int j = i + 1; j < count; j++)
            {
                if (responses[j] > responses[i])
                {
                    (responses[i], responses[j]) = (responses[j], responses[i]);
                    (dx[i], dx[j]) = (dx[j], dx[i]);
                    (dy[i], dy[j]) = (dy[j], dy[i]);
                }
            }
        }
        int keep = Math.Min(count, 3);
        return new(true, Median(dx[..keep]), Median(dy[..keep]), Median(responses[..keep]));
    }

    private static double Median(Span<double> values)
    {
        values.Sort();
        return (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
    }

    private static PitchPhaseShift MeasureBlock(Mat previousBgr, Mat currentBgr, Rect rect, double minTextureStdDev)
    {
        using var prevCrop = new Mat(previousBgr, rect);
        using var currCrop = new Mat(currentBgr, rect);
        using var prevGray = FrameRoiMath.ToGray(prevCrop);
        using var currGray = FrameRoiMath.ToGray(currCrop);

        Cv2.MeanStdDev(prevGray, out _, out Scalar stdPrev);
        Cv2.MeanStdDev(currGray, out _, out Scalar stdCurr);
        if (stdPrev.Val0 < minTextureStdDev || stdCurr.Val0 < minTextureStdDev)
            return new PitchPhaseShift(false, 0, 0, 0);

        using var prevF = new Mat();
        using var currF = new Mat();
        prevGray.ConvertTo(prevF, MatType.CV_32FC1);
        currGray.ConvertTo(currF, MatType.CV_32FC1);
        using var hann = new Mat();
        Cv2.CreateHanningWindow(hann, prevF.Size(), MatType.CV_32FC1);

        var shift = Cv2.PhaseCorrelate(prevF, currF, hann, out double response);
        double dxNorm = shift.X / previousBgr.Width;
        double dyNorm = shift.Y / previousBgr.Height;
        return new PitchPhaseShift(true, dxNorm, dyNorm, double.IsFinite(response) ? response : 0);
    }

    private async Task<int> SendVerticalBatchAsync(int steps, double stepDyPerHeight, TimeSpan interval, CancellationToken ct)
    {
        int sent = 0;
        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Pure vertical step: dx is strictly zero.
            int delivered = await _input.MoveRelativeAsync(0, stepDyPerHeight, ct).ConfigureAwait(false);
            if (delivered != 0) sent++;
            if (i + 1 < steps && interval > TimeSpan.Zero)
                await _delayAsync(interval, ct).ConfigureAwait(false);
        }
        return sent;
    }
}
