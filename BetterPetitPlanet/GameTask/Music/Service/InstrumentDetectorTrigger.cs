using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Music.Rendering;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Music.Service;

/// <summary>
/// 乐器界面检测触发器。
/// 挂载于 TaskTriggerDispatcher，接入 GameTaskManager 实时截图流，驱动多乐器分阶段高效识别。
/// 接入 InstrumentStateMachine 进行生命周期驱动与按需频率节流，
/// 结合 Direct3D11 局部 ROI 直读与乱序丢弃机制，实现极低开销与高并发时序安全。
/// </summary>
public sealed class InstrumentDetectorTrigger : ITaskTrigger
{
    private readonly InstrumentDetector _detector;
    private readonly InstrumentStateMachine? _stateMachine;
    private readonly ILogger<InstrumentDetectorTrigger>? _logger;

    private int _isProcessing;
    private long _lastProcessTimestamp;

    private long _sequenceCounter;
    private long _lastCompletedSequence;
    private readonly object _sequenceLock = new();

    public string Name => "乐器检测";
    public bool IsEnabled { get; set; } = true;
    public int Priority => 25;

    public InstrumentStateMachine? StateMachine => _stateMachine;

    public InstrumentDetectorTrigger(
        InstrumentDetector detector,
        InstrumentStateMachine? stateMachine = null,
        ILogger<InstrumentDetectorTrigger>? logger = null)
    {
        _detector = detector;
        _stateMachine = stateMachine;
        _logger = logger;
    }

    public void OnCapture(CaptureContent content)
    {
        if (!IsEnabled || !content.IsValid)
        {
            return;
        }

        double nowMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

        // 若接入状态机，由状态机当前生命周期（Idle / Probing / Confirmed / Active / Lost）决定是否需要处理本帧
        if (_stateMachine != null)
        {
            if (!_stateMachine.ShouldProcessCapture(nowMs))
            {
                return;
            }
        }
        else
        {
            // 回退静态节流：约 400ms 触发一次
            long now = Stopwatch.GetTimestamp();
            double elapsedMs = (double)(now - _lastProcessTimestamp) * 1000 / Stopwatch.Frequency;
            if (elapsedMs < 400)
            {
                return;
            }
        }

        // 避免上一帧识别仍在运算时产生堆积
        if (Interlocked.CompareExchange(ref _isProcessing, 1, 0) != 0)
        {
            return;
        }

        _lastProcessTimestamp = Stopwatch.GetTimestamp();

        int frameW = content.Width;
        int frameH = content.Height;
        if (frameW <= 0 || frameH <= 0)
        {
            Interlocked.Exchange(ref _isProcessing, 0);
            return;
        }

        // 内存优化：严禁全画幅克隆 2560x1440 BGRA 图像 (14.7MB)！
        // 使用底部居中统一缩放 ROI（兼容 16:9 及非 16:9 窗口化/16:10/带鱼屏），仅回读局部区域。
        var roiRect = InstrumentDetector.ComputeInstrumentRoi(frameW, frameH);
        int effectiveRoiX = roiRect.X;
        int effectiveRoiY = roiRect.Y;
        int effectiveFullW = frameW;
        int effectiveFullH = frameH;

        Mat roiCopy;
        try
        {
            using var diagnosticClone = MusicOverlayDiagnostics.Measure(MusicOverlayDiagnostics.Metric.OcrCloneMs);

            // 优先通过 GPU 直接回读局部 ROI
            using var roiFrame = content.GetRoi(roiRect);
            if (roiFrame != null && !roiFrame.Frame.Empty())
            {
                roiCopy = roiFrame.Frame.Clone();
                if (roiFrame.RoiRect.Width > 0 && roiFrame.RoiRect.Height > 0)
                {
                    effectiveRoiX = roiFrame.RoiRect.X;
                    effectiveRoiY = roiFrame.RoiRect.Y;
                }
                if (roiFrame.OriginalWindowSize.Width > 0 && roiFrame.OriginalWindowSize.Height > 0)
                {
                    effectiveFullW = roiFrame.OriginalWindowSize.Width;
                    effectiveFullH = roiFrame.OriginalWindowSize.Height;
                }
            }
            else
            {
                var full = content.Frame;
                if (full == null || full.Empty())
                {
                    Interlocked.Exchange(ref _isProcessing, 0);
                    return;
                }
                effectiveFullW = full.Width;
                effectiveFullH = full.Height;
                var fullRoi = InstrumentDetector.ComputeInstrumentRoi(effectiveFullW, effectiveFullH);
                effectiveRoiX = fullRoi.X;
                effectiveRoiY = fullRoi.Y;
                using var subMat = new Mat(full, fullRoi);
                roiCopy = subMat.Clone();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to clone instrument ROI for detection");
            Interlocked.Exchange(ref _isProcessing, 0);
            return;
        }

        long currentSequence = Interlocked.Increment(ref _sequenceCounter);
        long diagnosticPosted = MusicOverlayDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;

        _ = Task.Run(() =>
        {
            try
            {
                if (diagnosticPosted != 0)
                {
                    MusicOverlayDiagnostics.Record(
                        MusicOverlayDiagnostics.Metric.OcrQueueMs,
                        (Stopwatch.GetTimestamp() - diagnosticPosted) * 1000.0 / Stopwatch.Frequency);
                }

                using var diagnosticWork = MusicOverlayDiagnostics.Measure(MusicOverlayDiagnostics.Metric.OcrWorkMs);

                // 乱序丢弃检查：若在排队期间已被更高序号的帧完成，直接丢弃
                lock (_sequenceLock)
                {
                    if (currentSequence < _lastCompletedSequence)
                    {
                        _logger?.LogDebug("Skipping superseded detection frame: seq {Seq} < latest {Latest}", currentSequence, _lastCompletedSequence);
                        return;
                    }
                }

                // 送入分阶段多乐器识别引擎（状态机由 MusicSessionCoordinator -> MusicReadinessGate 单一路径汇报，避免同帧重复计数）
                _detector.DetectFull(roiCopy, effectiveRoiX, effectiveRoiY, effectiveFullW, effectiveFullH, currentSequence);

                // 完成后更新最新生效序号
                lock (_sequenceLock)
                {
                    if (currentSequence >= _lastCompletedSequence)
                    {
                        _lastCompletedSequence = currentSequence;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Exception in InstrumentDetectorTrigger processing");
            }
            finally
            {
                roiCopy.Dispose();
                Interlocked.Exchange(ref _isProcessing, 0);
            }
        });
    }
}
