using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameCapture;
using BetterPetitPlanet.GameCapture.BitBlt;
using BetterPetitPlanet.GameCapture.Engines.PrintWindow;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Vanara.PInvoke;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class SharedCaptureAndBgInputTest
{
    private sealed class FakeGameCapture : IGameCapture
    {
        private readonly Func<GameCaptureFrame?> _frameProducer;

        public FakeGameCapture(CaptureModes mode, Func<GameCaptureFrame?> frameProducer)
        {
            Mode = mode;
            _frameProducer = frameProducer;
        }

        public CaptureModes Mode { get; }
        public bool IsCapturing { get; private set; }
        public nint StartedHwnd { get; private set; }
        public Dictionary<string, object>? LastSettings { get; private set; }
        public bool Disposed { get; private set; }
        public int StopCount { get; private set; }

        public void Start(nint hWnd, Dictionary<string, object>? settings = null)
        {
            StartedHwnd = hWnd;
            LastSettings = settings != null ? new Dictionary<string, object>(settings) : null;
            IsCapturing = hWnd != IntPtr.Zero;
        }

        public GameCaptureFrame? Capture() => IsCapturing ? _frameProducer() : null;

        public void Stop()
        {
            StopCount++;
            IsCapturing = false;
        }

        public void Dispose()
        {
            Stop();
            Disposed = true;
        }
    }

    [Fact]
    public void SharedCapture_StaleFrameDetection_RespectsMaximumFrameAge()
    {
        long nowMs = 10_000;
        var created = new List<FakeGameCapture>();
        using var service = new SharedGameCaptureService(
            captureFactory: mode =>
            {
                var fake = new FakeGameCapture(mode, () => new GameCaptureFrame(new Mat(64, 64, MatType.CV_8UC3, new Scalar(10, 20, 30))));
                created.Add(fake);
                return fake;
            },
            staticFallbackProvider: _ => null,
            clockMs: () => nowMs,
            maximumFrameAge: TimeSpan.FromMilliseconds(1000),
            pollIntervalMs: 250);

        service.ReplaceCapture(CaptureModes.PrintWindow, (nint)0x1001, autoFixWin11BitBlt: false);
        Assert.True(service.PollOnce(allowStaticFallback: false));

        using (var fresh = service.TryGetLatestFrame(allowStale: false))
        {
            Assert.NotNull(fresh);
            Assert.False(fresh!.IsStale);
            Assert.False(fresh.IsFallback);
        }

        // Advance past maximumFrameAge (1000ms)
        nowMs += 1200;
        Assert.Null(service.TryGetLatestFrame(allowStale: false));

        using (var stale = service.TryGetLatestFrame(allowStale: true))
        {
            Assert.NotNull(stale);
            Assert.True(stale!.IsStale);
        }
    }

    [Fact]
    public void SharedCapture_ReplaceCapture_DisposesOldEngineAndPassesWin11Setting()
    {
        var created = new List<FakeGameCapture>();
        using var service = new SharedGameCaptureService(
            captureFactory: mode =>
            {
                var fake = new FakeGameCapture(mode, () => new GameCaptureFrame(new Mat(32, 32, MatType.CV_8UC3, new Scalar(5, 5, 5))));
                created.Add(fake);
                return fake;
            },
            staticFallbackProvider: _ => null,
            pollIntervalMs: 250);

        service.ReplaceCapture(CaptureModes.WindowsGraphicsCapture, (nint)0x2001, autoFixWin11BitBlt: false);
        Assert.Single(created);
        Assert.Equal(CaptureModes.WindowsGraphicsCapture, service.ActiveCaptureMode);

        service.ReplaceCapture(CaptureModes.PrintWindow, (nint)0x2001, autoFixWin11BitBlt: true);
        Assert.Equal(2, created.Count);
        Assert.True(created[0].Disposed);
        Assert.Equal(CaptureModes.PrintWindow, service.ActiveCaptureMode);
        Assert.NotNull(created[1].LastSettings);
        Assert.Equal(true, created[1].LastSettings![PrintWindowCapture.AutoFixWin11BitBltSettingKey]);
    }

    [Fact]
    public void SharedCapture_SwitchTarget_ReplacesHandleAndDisposesPreviousCapture()
    {
        var created = new List<FakeGameCapture>();
        using var service = new SharedGameCaptureService(
            captureFactory: mode =>
            {
                var fake = new FakeGameCapture(mode, () => new GameCaptureFrame(new Mat(32, 32, MatType.CV_8UC3, new Scalar(20, 30, 40))));
                created.Add(fake);
                return fake;
            },
            staticFallbackProvider: _ => null,
            pollIntervalMs: 250);

        service.ReplaceCapture(CaptureModes.PrintWindow, (nint)0x3001);
        service.SwitchTarget((nint)0x3002);

        Assert.Equal(2, created.Count);
        Assert.True(created[0].Disposed);
        Assert.Equal((nint)0x3002, created[1].StartedHwnd);
        Assert.Equal((nint)0x3002, service.TargetHwnd);
    }

    [Fact]
    public void SharedCapture_WgcStaticScene_TriggersPrintWindowFallbackWithFlag()
    {
        long nowMs = 5_000;
        bool producePrimary = true;
        int fallbackCalls = 0;

        using var service = new SharedGameCaptureService(
            captureFactory: mode => new FakeGameCapture(mode, () =>
                producePrimary
                    ? new GameCaptureFrame(new Mat(48, 48, MatType.CV_8UC3, new Scalar(10, 40, 80)))
                    : null),
            staticFallbackProvider: _ =>
            {
                fallbackCalls++;
                return new Mat(48, 48, MatType.CV_8UC3, new Scalar(90, 100, 110));
            },
            clockMs: () => nowMs,
            staticFallbackThreshold: TimeSpan.FromMilliseconds(120),
            pollIntervalMs: 250);

        service.ReplaceCapture(CaptureModes.WindowsGraphicsCapture, (nint)0x4001);
        Assert.True(service.PollOnce(allowStaticFallback: true));

        // WGC stops producing frames (static screen) and threshold elapses
        producePrimary = false;
        nowMs += 180;
        Assert.True(service.PollOnce(allowStaticFallback: true));
        Assert.Equal(1, fallbackCalls);

        using var latest = service.TryGetLatestFrame(allowStale: false);
        Assert.NotNull(latest);
        Assert.True(latest!.IsFallback);
        Assert.Equal(48, latest.Frame.Width);
    }

    [Fact]
    public void PrintWindowSession_IsFrameAllBlack_DetectsPureBlackAndNonBlackFrames()
    {
        using var pureBlack = new Mat(120, 160, MatType.CV_8UC3, Scalar.All(0));
        Assert.True(PrintWindowSession.IsFrameAllBlack(pureBlack));

        // Single non-zero pixel off the 4x4 grid must still be detected as non-black
        using var singlePixel = new Mat(120, 160, MatType.CV_8UC3, Scalar.All(0));
        singlePixel.Set(1, 1, new Vec3b(0, 1, 0));
        Assert.False(PrintWindowSession.IsFrameAllBlack(singlePixel));

        using var litFrame = new Mat(120, 160, MatType.CV_8UC3, new Scalar(12, 34, 56));
        Assert.False(PrintWindowSession.IsFrameAllBlack(litFrame));
    }

    [Fact]
    public void PrintWindowSession_FallbackChain_SwitchesToBitBltWhenPrintWindowReturnsBlack()
    {
        var attemptedFlags = new List<uint>();
        bool bitBltCalled = false;
        bool currentIsBlack = true;

        var outcome = PrintWindowSession.ExecuteCaptureFallbackChain(
            usePureBitBlt: false,
            tryPrintWindow: flags =>
            {
                attemptedFlags.Add(flags);
                currentIsBlack = true;
                return true; // API returns true, but pixels are all black
            },
            tryBitBlt: () =>
            {
                bitBltCalled = true;
                currentIsBlack = false; // BitBlt recovers real frame
                return true;
            },
            isCurrentBufferBlack: () => currentIsBlack);

        Assert.Equal(3, attemptedFlags.Count);
        Assert.True(bitBltCalled);
        Assert.True(outcome.Succeeded);
        Assert.False(outcome.IsAllBlack);
        Assert.True(outcome.UsedBitBltFallback);
        Assert.Null(outcome.DiagnosticHint);
    }

    [Fact]
    public void PrintWindowSession_FallbackChain_ReportsDiagnosticHintWhenAllAttemptsBlack()
    {
        var outcome = PrintWindowSession.ExecuteCaptureFallbackChain(
            usePureBitBlt: false,
            tryPrintWindow: _ => true,
            tryBitBlt: () => true,
            isCurrentBufferBlack: () => true);

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.IsAllBlack);
        Assert.True(outcome.UsedBitBltFallback);
        Assert.Equal(PrintWindowSession.BlackFrameDiagnosticHint, outcome.DiagnosticHint);
    }

    [Fact]
    public void PrintWindowCapture_StartSettings_AppliesWin11FixOnlyWhenEnabled()
    {
        int fixCount = 0;
        using var capture = new PrintWindowCapture(usePureBitBlt: false, applyWin11FixAction: () => fixCount++);

        capture.Start(IntPtr.Zero, PrintWindowCapture.CreateStartSettings(autoFixWin11BitBlt: false));
        Assert.Equal(0, fixCount);
        Assert.False(capture.AutoFixWin11BitBltApplied);

        capture.Start(IntPtr.Zero, PrintWindowCapture.CreateStartSettings(autoFixWin11BitBlt: true));
        Assert.Equal(1, fixCount);
        Assert.True(capture.AutoFixWin11BitBltApplied);
    }

    [Fact]
    public void CaptureModes_BitBlt_IsIndependentPureBitBltEngine()
    {
        Assert.Equal(CaptureModes.BitBlt, "BitBlt".ToCaptureMode());
        Assert.Equal(CaptureModes.PrintWindow, "PrintWindow".ToCaptureMode());
        Assert.NotEqual(CaptureModes.PrintWindow, CaptureModes.BitBlt);

        using var capture = GameCaptureFactory.Create(CaptureModes.BitBlt);
        var bitBltCapture = Assert.IsType<BitBltCapture>(capture);
        Assert.True(bitBltCapture.UsePureBitBlt);
    }

    [Fact]
    public void AutomationInputHelper_PackClientCoordinates_EncodesAndDecodesAccurately()
    {
        IntPtr packed = AutomationInputHelper.PackClientCoordinates(1280, 720);
        Assert.Equal((720 << 16) | (1280 & 0xFFFF), packed.ToInt64());

        var (x, y) = AutomationInputHelper.UnpackClientCoordinates(packed);
        Assert.Equal(1280, x);
        Assert.Equal(720, y);

        IntPtr origin = AutomationInputHelper.PackClientCoordinates(0, 0);
        Assert.Equal(IntPtr.Zero, origin);
    }

    [Fact]
    public void AutomationInputHelper_BackgroundMouseClick_PostsExpectedSequenceAndCoordinates()
    {
        var messages = new List<(IntPtr Hwnd, uint Msg, IntPtr WParam, IntPtr LParam)>();
        var targetHwnd = (IntPtr)0x55AA;
        int sleptMs = 0;

        bool ok = AutomationInputHelper.BackgroundMouseClick(
            targetHwnd,
            clientX: 640,
            clientY: 360,
            holdMs: 40,
            postMessage: (h, m, w, l) =>
            {
                messages.Add((h, m, w, l));
                return true;
            },
            sleep: ms => sleptMs = ms);

        Assert.True(ok);
        Assert.Equal(40, sleptMs);
        Assert.Equal(4, messages.Count);

        IntPtr expectedLParam = AutomationInputHelper.PackClientCoordinates(640, 360);
        Assert.Equal((targetHwnd, AutomationInputHelper.WmMouseMove, IntPtr.Zero, expectedLParam), messages[0]);
        Assert.Equal((targetHwnd, AutomationInputHelper.WmLButtonDown, AutomationInputHelper.MkLButton, expectedLParam), messages[1]);
        Assert.Equal((targetHwnd, AutomationInputHelper.WmMouseMove, IntPtr.Zero, expectedLParam), messages[2]);
        Assert.Equal((targetHwnd, AutomationInputHelper.WmLButtonUp, IntPtr.Zero, expectedLParam), messages[3]);

        // Zero handle must be rejected without posting
        Assert.False(AutomationInputHelper.BackgroundMouseDown(IntPtr.Zero, 10, 10, (_, _, _, _) => true));
    }

    [Fact]
    public void AutomationBackgroundInputOptions_DefaultSafeAndPolicyGated()
    {
        var options = new AutomationBackgroundInputOptions();
        Assert.False(options.EnableBackgroundMode);
        Assert.Equal(WindowFocusLossPolicy.PauseOnFocusLoss, options.FocusLossPolicy);
        Assert.False(options.CanUseBackgroundMouse);

        options.EnableBackgroundMode = true;
        Assert.False(options.CanUseBackgroundMouse);

        options.FocusLossPolicy = WindowFocusLossPolicy.BackgroundMouseOnly;
        Assert.True(options.CanUseBackgroundMouse);
    }

    [Fact]
    public void SharedCapture_CaptureGameFrameAndRoi_ReuseSingleEngineAndSliceRoi()
    {
        var created = new List<FakeGameCapture>();
        using var service = new SharedGameCaptureService(
            captureFactory: mode =>
            {
                var fake = new FakeGameCapture(mode, () => new GameCaptureFrame(new Mat(120, 200, MatType.CV_8UC3, new Scalar(30, 60, 90))));
                created.Add(fake);
                return fake;
            },
            staticFallbackProvider: _ => null,
            pollIntervalMs: 250);

        using var full = service.CaptureGameFrame((nint)0x4001);
        Assert.NotNull(full);
        Assert.Equal(200, full!.Frame.Width);
        Assert.Equal(120, full.Frame.Height);

        using var roi = service.CaptureRoi((nint)0x4001, new Rect(20, 10, 80, 50));
        Assert.NotNull(roi);
        Assert.Equal(80, roi!.Frame.Width);
        Assert.Equal(50, roi.Frame.Height);
        Assert.Equal(new Rect(20, 10, 80, 50), roi.RoiRect);

        // Both full-frame and ROI must reuse the exact same single underlying capture instance.
        Assert.Single(created);
    }

    [Fact]
    public void SharedCapture_InvalidWindowHandle_SkipsEngineCreationWithoutThrowing()
    {
        int factoryCalls = 0;
        using var service = new SharedGameCaptureService(
            captureFactory: mode =>
            {
                factoryCalls++;
                return new FakeGameCapture(mode, () => null);
            },
            staticFallbackProvider: _ => null,
            pollIntervalMs: 250,
            windowValidator: _ => false);

        Assert.False(service.EnsureStarted((nint)0x500F2));
        Assert.Null(service.CaptureClientFrame((nint)0x500F2));
        Assert.Equal(0, factoryCalls);
        Assert.False(service.IsReady);
    }

    [Fact]
    public void PrintWindowSession_ReleaseBufferAfterDispose_FreesInsteadOfPooling()
    {
        HWND desktop = User32.GetDesktopWindow();
        var session = new PrintWindowSession(desktop, 64, 64, usePureBitBlt: true);

        IntPtr buffer = session.AcquireBuffer();
        var mat = PrintWindowMat.FromPixelData(session, 64, 64, MatType.CV_8UC3, buffer, (64 * 3 + 3) & ~3);

        // Dispose session before frame (exact order that previously leaked Marshal.AllocHGlobal memory)
        session.Dispose();
        Assert.True(session.IsDisposed);
        Assert.Equal(0, session.PooledBufferCount);

        mat.Dispose();
        mat.Dispose(); // Double-dispose must remain safe

        Assert.Equal(0, session.PooledBufferCount);
    }

    [Fact]
    public void PrintWindowSession_ReleaseBuffer_CapsPoolSize()
    {
        HWND desktop = User32.GetDesktopWindow();
        using var session = new PrintWindowSession(desktop, 64, 64, usePureBitBlt: true);

        var buffers = new List<IntPtr>();
        for (int i = 0; i < PrintWindowSession.MaxPooledBuffers + 3; i++)
        {
            buffers.Add(session.AcquireBuffer());
        }

        foreach (var buffer in buffers)
        {
            session.ReleaseBuffer(buffer);
        }

        Assert.Equal(PrintWindowSession.MaxPooledBuffers, session.PooledBufferCount);
    }
}
