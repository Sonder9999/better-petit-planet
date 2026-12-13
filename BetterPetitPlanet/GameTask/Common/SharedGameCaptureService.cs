using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameCapture;
using BetterPetitPlanet.GameCapture.Engines.PrintWindow;
using BetterPetitPlanet.GameCapture.Graphics;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// 不可变共享帧快照，基于原子引用计数防止跨消费者并发释放冲突。
/// </summary>
public sealed class SharedCaptureFrameSnapshot
{
    private readonly Mat _frame;
    private int _refCount = 1;

    public SharedCaptureFrameSnapshot(
        Mat frame,
        long sequence,
        long capturedAtMs,
        nint targetHwnd,
        CaptureModes captureMode,
        bool isFallback)
    {
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));
        Sequence = sequence;
        CapturedAtMs = capturedAtMs;
        TargetHwnd = targetHwnd;
        CaptureMode = captureMode;
        IsFallback = isFallback;
        Width = frame.Empty() ? 0 : frame.Width;
        Height = frame.Empty() ? 0 : frame.Height;
    }

    public long Sequence { get; }
    public long CapturedAtMs { get; }
    public nint TargetHwnd { get; }
    public CaptureModes CaptureMode { get; }
    public bool IsFallback { get; }
    public int Width { get; }
    public int Height { get; }

    public Mat? TryCloneFrame()
    {
        if (!TryAddRef())
        {
            return null;
        }

        try
        {
            return _frame.Empty() ? null : _frame.Clone();
        }
        finally
        {
            Release();
        }
    }

    internal bool TryAddRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    internal void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            _frame.Dispose();
        }
    }
}

public sealed class SharedCaptureFrameResult : IDisposable
{
    public SharedCaptureFrameResult(
        Mat frame,
        long sequence,
        long capturedAtMs,
        CaptureModes captureMode,
        bool isFallback,
        bool isStale)
    {
        Frame = frame;
        Sequence = sequence;
        CapturedAtMs = capturedAtMs;
        CaptureMode = captureMode;
        IsFallback = isFallback;
        IsStale = isStale;
    }

    public Mat Frame { get; }
    public long Sequence { get; }
    public long CapturedAtMs { get; }
    public CaptureModes CaptureMode { get; }
    public bool IsFallback { get; }
    public bool IsStale { get; }

    public void Dispose()
    {
        Frame.Dispose();
    }
}

/// <summary>
/// 全局共享单线程取帧服务：
/// - 维护单一后台拉帧线程与唯一 IGameCapture 实例，按 Volatile 无锁发布最新帧快照；
/// - 支持运行时热切换 CaptureMode / 目标 hwnd 并安全释放旧引擎；
/// - 支持帧陈旧判定（默认 1000ms）与 WGC 静态画面（>120ms 无新帧）PrintWindow 按需补帧。
/// </summary>
public sealed class SharedGameCaptureService : IDisposable
{
    static SharedGameCaptureService()
    {
        GraphicsCapture.DiagnosticLog ??= message =>
            Serilog.Log.Warning("[GraphicsCapture] {Message}", message);
    }

    private static readonly Lazy<SharedGameCaptureService> LazyDefault = new(
        () => new SharedGameCaptureService(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static SharedGameCaptureService Default => LazyDefault.Value;

    private readonly Func<CaptureModes, IGameCapture> _captureFactory;
    private readonly Func<nint, Mat?> _staticFallbackProvider;
    private readonly Func<nint, bool> _windowValidator;
    private readonly Func<long> _clockMs;
    private readonly object _lifecycleLock = new();
    private readonly object _engineLock = new();
    private readonly object _fallbackLock = new();

    private IGameCapture? _activeCapture;
    private PrintWindowCapture? _fallbackCapture;
    private nint _fallbackHwnd;
    private bool _fallbackAutoFix;
    private Thread? _workerThread;
    private CancellationTokenSource? _workerCts;
    private SharedCaptureFrameSnapshot? _latestSnapshot;

    private long _sequence;
    private long _lastPrimaryFrameAtMs;
    private long _lastFallbackAttemptAtMs;
    private long _lastFallbackLogAtMs;
    private nint _targetHwnd;
    private CaptureModes _captureMode = CaptureModes.WindowsGraphicsCapture;
    private bool _autoFixWin11BitBlt;
    private bool _disposed;

    public SharedGameCaptureService(
        Func<CaptureModes, IGameCapture>? captureFactory = null,
        Func<nint, Mat?>? staticFallbackProvider = null,
        Func<long>? clockMs = null,
        TimeSpan? maximumFrameAge = null,
        TimeSpan? staticFallbackThreshold = null,
        int pollIntervalMs = 16,
        Func<nint, bool>? windowValidator = null)
    {
        _captureFactory = captureFactory ?? GameCaptureFactory.Create;
        _staticFallbackProvider = staticFallbackProvider ?? CaptureSinglePrintWindowFrame;
        _windowValidator = windowValidator ?? (captureFactory == null
            ? static hwnd => hwnd != IntPtr.Zero && User32.IsWindow(hwnd)
            : static hwnd => hwnd != IntPtr.Zero);
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        MaximumFrameAge = maximumFrameAge ?? TimeSpan.FromMilliseconds(1000);
        StaticFallbackThreshold = staticFallbackThreshold ?? TimeSpan.FromMilliseconds(120);
        PollIntervalMs = Math.Clamp(pollIntervalMs, 1, 250);
    }

    public TimeSpan MaximumFrameAge { get; set; }
    public TimeSpan StaticFallbackThreshold { get; set; }
    public int PollIntervalMs { get; set; }

    public CaptureModes ActiveCaptureMode
    {
        get
        {
            lock (_engineLock)
            {
                return _captureMode;
            }
        }
    }

    public nint TargetHwnd
    {
        get
        {
            lock (_engineLock)
            {
                return _targetHwnd;
            }
        }
    }

    public bool AutoFixWin11BitBlt
    {
        get
        {
            lock (_engineLock)
            {
                return _autoFixWin11BitBlt;
            }
        }
        set
        {
            lock (_engineLock)
            {
                _autoFixWin11BitBlt = value;
            }
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _workerThread != null && _workerThread.IsAlive && _workerCts != null && !_workerCts.IsCancellationRequested;
            }
        }
    }

    public PrintWindowDiagnostics? LastPrintWindowDiagnostics
    {
        get
        {
            lock (_engineLock)
            {
                return _activeCapture is PrintWindowCapture pw ? pw.LastDiagnostics : null;
            }
        }
    }

    public static Dictionary<string, object> BuildStartSettings(CaptureModes mode, bool autoFixWin11BitBlt)
    {
        return PrintWindowCapture.CreateStartSettings(
            autoFixWin11BitBlt: autoFixWin11BitBlt,
            usePureBitBlt: mode == CaptureModes.BitBlt);
    }

    public void ConfigureFromAppConfig(IConfigService? configService)
    {
        if (configService == null) return;
        var mode = configService.Config.General.CaptureMode.ToCaptureMode();
        lock (_engineLock)
        {
            _captureMode = mode;
        }
    }

    public bool EnsureStarted(nint hwnd, CaptureModes? captureMode = null, bool? autoFixWin11BitBlt = null)
    {
        if (_disposed || hwnd == IntPtr.Zero || !_windowValidator(hwnd))
        {
            return false;
        }

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return false;
            }

            CaptureModes desiredMode;
            bool desiredAutoFix;
            bool needsReplace;

            lock (_engineLock)
            {
                desiredMode = captureMode ?? _captureMode;
                desiredAutoFix = autoFixWin11BitBlt ?? _autoFixWin11BitBlt;
                needsReplace = _activeCapture == null ||
                               !_activeCapture.IsCapturing ||
                               _targetHwnd != hwnd ||
                               _captureMode != desiredMode ||
                               _autoFixWin11BitBlt != desiredAutoFix;
            }

            if (needsReplace)
            {
                ReplaceCaptureCore(desiredMode, hwnd, desiredAutoFix);
            }

            StartWorkerIfNeededLocked();
            return IsEngineReady();
        }
    }

    public void ReplaceCapture(CaptureModes captureMode, nint? hwnd = null, bool? autoFixWin11BitBlt = null)
    {
        if (_disposed) return;

        lock (_lifecycleLock)
        {
            if (_disposed) return;

            nint target;
            bool desiredAutoFix;
            lock (_engineLock)
            {
                target = hwnd ?? _targetHwnd;
                desiredAutoFix = autoFixWin11BitBlt ?? _autoFixWin11BitBlt;
            }

            ReplaceCaptureCore(captureMode, target, desiredAutoFix);

            if (target != IntPtr.Zero)
            {
                StartWorkerIfNeededLocked();
            }
        }
    }

    public void SwitchTarget(nint hwnd)
    {
        if (_disposed) return;

        lock (_lifecycleLock)
        {
            if (_disposed) return;
            CaptureModes currentMode;
            bool currentAutoFix;
            lock (_engineLock)
            {
                currentMode = _captureMode;
                currentAutoFix = _autoFixWin11BitBlt;
            }

            ReplaceCaptureCore(currentMode, hwnd, currentAutoFix);

            if (hwnd != IntPtr.Zero)
            {
                StartWorkerIfNeededLocked();
            }
        }
    }

    public bool IsSnapshotStale(SharedCaptureFrameSnapshot? snapshot, long? nowMs = null)
    {
        if (snapshot == null)
        {
            return true;
        }

        long current = nowMs ?? _clockMs();
        long ageMs = current - snapshot.CapturedAtMs;
        return ageMs > MaximumFrameAge.TotalMilliseconds;
    }

    public SharedCaptureFrameSnapshot? PeekLatestSnapshot() => Volatile.Read(ref _latestSnapshot);

    public SharedCaptureFrameResult? TryGetLatestFrame(bool allowStale = false)
    {
        var snapshot = Volatile.Read(ref _latestSnapshot);
        if (snapshot == null)
        {
            return null;
        }

        bool isStale = IsSnapshotStale(snapshot);
        if (isStale && !allowStale)
        {
            return null;
        }

        var cloned = snapshot.TryCloneFrame();
        if (cloned == null)
        {
            return null;
        }

        return new SharedCaptureFrameResult(
            cloned,
            snapshot.Sequence,
            snapshot.CapturedAtMs,
            snapshot.CaptureMode,
            snapshot.IsFallback,
            isStale);
    }

    public bool IsReady => IsEngineReady();

    /// <summary>
    /// 统一全画幅取帧接口（保留 GameCaptureFrame 元数据，供 GameTaskManager / CaptureTestWindow 直接复用）。
    /// 优先直接读取共享主引擎（WGC 内部按帧号缓存），若 WGC 暂无帧则回退至共享管道快照。
    /// </summary>
    public GameCaptureFrame? CaptureGameFrame(nint hwnd, bool allowFallback = true)
    {
        if (_disposed || hwnd == IntPtr.Zero)
        {
            return null;
        }

        EnsureStarted(hwnd);

        IGameCapture? capture;
        lock (_engineLock)
        {
            capture = _activeCapture;
        }

        if (capture != null && capture.IsCapturing)
        {
            try
            {
                var direct = capture.Capture();
                if (direct != null && !direct.Frame.Empty())
                {
                    Volatile.Write(ref _lastPrimaryFrameAtMs, _clockMs());
                    return direct;
                }
                direct?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SharedGameCaptureService] CaptureGameFrame direct failed: {ex.Message}");
            }
        }

        if (!allowFallback)
        {
            return null;
        }

        var fallbackMat = CaptureClientFrame(hwnd, allowScreenFallback: false);
        if (fallbackMat == null || fallbackMat.Empty())
        {
            fallbackMat?.Dispose();
            return null;
        }

        return new GameCaptureFrame(
            fallbackMat,
            captureRect: null,
            roiRect: new Rect(0, 0, fallbackMat.Width, fallbackMat.Height),
            originalWindowSize: new Size(fallbackMat.Width, fallbackMat.Height),
            captureTimestamp: DateTime.UtcNow,
            monotonicTimestampMs: Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
    }

    /// <summary>
    /// 统一局部 ROI 取帧接口：WGC 模式下直通 D3D11 GPU CopySubresourceRegion 零全屏回读，
    /// 其余模式或主引擎暂无帧时自动回退至共享帧裁切。
    /// </summary>
    public GameCaptureFrame? CaptureRoi(nint hwnd, Rect roi)
    {
        if (_disposed || hwnd == IntPtr.Zero)
        {
            return null;
        }

        EnsureStarted(hwnd);

        IGameCapture? capture;
        lock (_engineLock)
        {
            capture = _activeCapture;
        }

        if (capture != null && capture.IsCapturing)
        {
            try
            {
                var directRoi = capture.CaptureRoi(roi);
                if (directRoi != null && !directRoi.Frame.Empty())
                {
                    Volatile.Write(ref _lastPrimaryFrameAtMs, _clockMs());
                    return directRoi;
                }
                directRoi?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SharedGameCaptureService] CaptureRoi direct failed: {ex.Message}");
            }
        }

        using var full = CaptureClientFrame(hwnd, allowScreenFallback: false);
        if (full == null || full.Empty())
        {
            return null;
        }

        int x = Math.Clamp(roi.X, 0, full.Width - 1);
        int y = Math.Clamp(roi.Y, 0, full.Height - 1);
        int w = Math.Clamp(roi.Width, 1, full.Width - x);
        int h = Math.Clamp(roi.Height, 1, full.Height - y);
        using var sub = new Mat(full, new Rect(x, y, w, h));
        return new GameCaptureFrame(
            sub.Clone(),
            captureRect: null,
            roiRect: new Rect(x, y, w, h),
            originalWindowSize: new Size(full.Width, full.Height),
            captureTimestamp: DateTime.UtcNow,
            monotonicTimestampMs: Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
    }

    /// <summary>
    /// 统一按需取帧接口：返回游戏客户区 3 通道 BGR Mat。
    /// 优先返回共享管道最新有效帧；WGC 静态画面超过阈值时保留主帧或按需用 PrintWindow 补帧并标记 IsFallback。
    /// </summary>
    public Mat? CaptureClientFrame(nint hwnd, bool allowScreenFallback = false)
    {
        if (_disposed || hwnd == IntPtr.Zero)
        {
            return null;
        }

        EnsureStarted(hwnd);

        var latest = TryGetLatestFrame(allowStale: false);
        if (latest != null)
        {
            if (ShouldAttemptStaticFallback(latest.CaptureMode, latest.CapturedAtMs))
            {
                var fallback = TryCaptureStaticFallback(hwnd);
                if (fallback != null)
                {
                    latest.Dispose();
                    return fallback;
                }
            }

            return latest.Frame;
        }

        // 尚未收到后台线程首帧或帧已陈旧时，主动同步轮询一次主捕获引擎
        if (PollOnce(allowStaticFallback: true))
        {
            var polled = TryGetLatestFrame(allowStale: false);
            if (polled != null)
            {
                return polled.Frame;
            }
        }

        // 若主引擎处于 WGC 静态画面状态，尝试一次性 PrintWindow 补帧
        var fallbackOnDemand = TryCaptureStaticFallback(hwnd);
        if (fallbackOnDemand != null)
        {
            return fallbackOnDemand;
        }

        // 仅在显式允许且主捕获完全不可用时，保留上一有效帧（即使陈旧）作为最后兜底
        if (allowScreenFallback)
        {
            var stale = TryGetLatestFrame(allowStale: true);
            if (stale != null)
            {
                return stale.Frame;
            }
        }

        return null;
    }

    /// <summary>
    /// 执行单次轮询并将有效帧发布至 Volatile 快照槽位（也供单元测试直接驱动）。
    /// </summary>
    public bool PollOnce(bool allowStaticFallback = true)
    {
        IGameCapture? capture;
        nint hwnd;
        CaptureModes mode;
        lock (_engineLock)
        {
            capture = _activeCapture;
            hwnd = _targetHwnd;
            mode = _captureMode;
        }

        if (capture == null || !capture.IsCapturing || hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            using var captured = capture.Capture();
            if (captured != null && !captured.Frame.Empty())
            {
                var normalized = NormalizeToClientBgr(captured.Frame, hwnd);
                if (normalized != null)
                {
                    long now = _clockMs();
                    Volatile.Write(ref _lastPrimaryFrameAtMs, now);
                    PublishSnapshot(normalized, now, hwnd, mode, isFallback: false);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SharedGameCaptureService] PollOnce failed: {ex.Message}");
        }

        if (allowStaticFallback && IsWgcMode(mode))
        {
            long now = _clockMs();
            long lastPrimary = Volatile.Read(ref _lastPrimaryFrameAtMs);
            if (lastPrimary == 0 || now - lastPrimary >= StaticFallbackThreshold.TotalMilliseconds)
            {
                var fallback = TryCaptureStaticFallback(hwnd);
                if (fallback != null)
                {
                    fallback.Dispose();
                    return true;
                }
            }
        }

        return false;
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? worker;

        lock (_lifecycleLock)
        {
            cts = _workerCts;
            _workerCts = null;
            worker = _workerThread;
            _workerThread = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (worker != null && worker.IsAlive && Thread.CurrentThread != worker)
        {
            worker.Join(TimeSpan.FromMilliseconds(500));
        }

        cts?.Dispose();

        IGameCapture? oldCapture;
        lock (_engineLock)
        {
            oldCapture = _activeCapture;
            _activeCapture = null;
            _targetHwnd = IntPtr.Zero;
        }

        DisposeCaptureSafe(oldCapture);
        DisposeFallbackCapture();
        ReplaceSnapshot(null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void ReplaceCaptureCore(CaptureModes captureMode, nint hwnd, bool autoFixWin11BitBlt)
    {
        IGameCapture? oldCapture;
        IGameCapture? newCapture = null;
        nint effectiveHwnd = hwnd != IntPtr.Zero && _windowValidator(hwnd) ? hwnd : IntPtr.Zero;

        if (effectiveHwnd != IntPtr.Zero)
        {
            newCapture = _captureFactory(captureMode);
            var settings = BuildStartSettings(captureMode, autoFixWin11BitBlt);
            try
            {
                newCapture.Start(effectiveHwnd, settings);
            }
            catch
            {
                DisposeCaptureSafe(newCapture);
                throw;
            }
        }

        lock (_engineLock)
        {
            oldCapture = _activeCapture;
            _activeCapture = newCapture;
            _captureMode = captureMode;
            _targetHwnd = effectiveHwnd;
            _autoFixWin11BitBlt = autoFixWin11BitBlt;
            Volatile.Write(ref _lastPrimaryFrameAtMs, 0);
            Volatile.Write(ref _lastFallbackAttemptAtMs, 0);
        }

        DisposeCaptureSafe(oldCapture);
        DisposeFallbackCapture();
        ReplaceSnapshot(null);
    }

    private void StartWorkerIfNeededLocked()
    {
        if (_workerThread != null && _workerThread.IsAlive && _workerCts != null && !_workerCts.IsCancellationRequested)
        {
            return;
        }

        _workerCts?.Dispose();
        var cts = new CancellationTokenSource();
        _workerCts = cts;

        var thread = new Thread(() => WorkerLoop(cts.Token))
        {
            Name = "SharedGameCaptureWorker",
            IsBackground = true
        };
        _workerThread = thread;
        thread.Start();
    }

    private void WorkerLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_disposed)
        {
            try
            {
                PollOnce(allowStaticFallback: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SharedGameCaptureService] WorkerLoop error: {ex.Message}");
            }

            int delay = Math.Clamp(PollIntervalMs, 1, 250);
            if (token.WaitHandle.WaitOne(delay))
            {
                break;
            }
        }
    }

    private bool IsEngineReady()
    {
        lock (_engineLock)
        {
            return _activeCapture != null && _activeCapture.IsCapturing && _targetHwnd != IntPtr.Zero;
        }
    }

    private bool ShouldAttemptStaticFallback(CaptureModes mode, long lastCapturedAtMs)
    {
        if (!IsWgcMode(mode))
        {
            return false;
        }

        long now = _clockMs();
        return now - lastCapturedAtMs >= StaticFallbackThreshold.TotalMilliseconds;
    }

    private Mat? TryCaptureStaticFallback(nint hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;

        long now = _clockMs();
        long lastAttempt = Volatile.Read(ref _lastFallbackAttemptAtMs);
        if (lastAttempt != 0 && now - lastAttempt < StaticFallbackThreshold.TotalMilliseconds)
        {
            return null;
        }

        Volatile.Write(ref _lastFallbackAttemptAtMs, now);

        long lastLog = Volatile.Read(ref _lastFallbackLogAtMs);
        if (lastLog == 0 || now - lastLog >= 10_000)
        {
            Volatile.Write(ref _lastFallbackLogAtMs, now);
            Serilog.Log.Warning("[SharedGameCaptureService] WGC 主帧暂未到达，触发 PrintWindow 补帧兜底 (hwnd=0x{Hwnd:X}, mode={Mode})", (long)hwnd, ActiveCaptureMode);
        }

        try
        {
            using var rawFallback = _staticFallbackProvider(hwnd);
            if (rawFallback == null || rawFallback.Empty())
            {
                return null;
            }

            var normalized = NormalizeToClientBgr(rawFallback, hwnd);
            if (normalized == null)
            {
                return null;
            }

            // 发布一份归快照所有，再克隆一份返回给按需调用方
            var returnClone = normalized.Clone();
            PublishSnapshot(normalized, now, hwnd, ActiveCaptureMode, isFallback: true);
            return returnClone;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SharedGameCaptureService] Static fallback failed: {ex.Message}");
            return null;
        }
    }

    private Mat? CaptureSinglePrintWindowFrame(nint hwnd)
    {
        if (_disposed || hwnd == IntPtr.Zero) return null;

        bool autoFix = AutoFixWin11BitBlt;
        lock (_fallbackLock)
        {
            if (_disposed) return null;

            if (_fallbackCapture == null ||
                !_fallbackCapture.IsCapturing ||
                _fallbackHwnd != hwnd ||
                _fallbackAutoFix != autoFix)
            {
                DisposeCaptureSafe(_fallbackCapture);
                _fallbackCapture = new PrintWindowCapture();
                var settings = BuildStartSettings(CaptureModes.PrintWindow, autoFix);
                _fallbackCapture.Start(hwnd, settings);
                _fallbackHwnd = hwnd;
                _fallbackAutoFix = autoFix;
            }

            using var frame = _fallbackCapture.Capture();
            if (frame == null || frame.Frame.Empty() || PrintWindowSession.IsFrameAllBlack(frame.Frame))
            {
                return null;
            }

            return frame.Frame.Clone();
        }
    }

    private void DisposeFallbackCapture()
    {
        PrintWindowCapture? oldFallback;
        lock (_fallbackLock)
        {
            oldFallback = _fallbackCapture;
            _fallbackCapture = null;
            _fallbackHwnd = IntPtr.Zero;
        }

        DisposeCaptureSafe(oldFallback);
    }

    private void PublishSnapshot(Mat ownedFrame, long capturedAtMs, nint hwnd, CaptureModes mode, bool isFallback)
    {
        long seq = Interlocked.Increment(ref _sequence);
        var next = new SharedCaptureFrameSnapshot(ownedFrame, seq, capturedAtMs, hwnd, mode, isFallback);
        ReplaceSnapshot(next);
    }

    private void ReplaceSnapshot(SharedCaptureFrameSnapshot? next)
    {
        var previous = Interlocked.Exchange(ref _latestSnapshot, next);
        previous?.Release();
    }

    private static bool IsWgcMode(CaptureModes mode) =>
        mode == CaptureModes.WindowsGraphicsCapture || mode == CaptureModes.WindowsGraphicsCaptureHdr;

    private static Mat? NormalizeToClientBgr(Mat source, nint hwnd)
    {
        if (source == null || source.Empty())
        {
            return null;
        }

        Mat bgr;
        if (source.Channels() == 4)
        {
            bgr = new Mat();
            Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
        }
        else if (source.Channels() == 1)
        {
            bgr = new Mat();
            Cv2.CvtColor(source, bgr, ColorConversionCodes.GRAY2BGR);
        }
        else
        {
            bgr = source.Clone();
        }

        // 若捕获帧大于客户区（包含标题栏/边框），自动裁切到客户区右下对齐区域
        var clientRect = AutomationFrameHelper.ReadClientRect(hwnd);
        if (clientRect.Width > 0 && clientRect.Height > 0 &&
            (bgr.Width > clientRect.Width || bgr.Height > clientRect.Height))
        {
            int cropW = Math.Min(clientRect.Width, bgr.Width);
            int cropH = Math.Min(clientRect.Height, bgr.Height);
            int offsetX = Math.Clamp((bgr.Width - cropW) / 2, 0, bgr.Width - cropW);
            int offsetY = Math.Clamp(bgr.Height - cropH, 0, bgr.Height - cropH);
            using var sub = new Mat(bgr, new Rect(offsetX, offsetY, cropW, cropH));
            var cropped = sub.Clone();
            bgr.Dispose();
            return cropped;
        }

        return bgr;
    }

    private static void DisposeCaptureSafe(IGameCapture? capture)
    {
        if (capture == null) return;
        try { capture.Stop(); } catch { }
        try { capture.Dispose(); } catch { }
    }
}
