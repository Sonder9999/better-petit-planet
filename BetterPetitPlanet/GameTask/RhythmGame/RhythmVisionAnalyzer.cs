using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Extensions;

namespace BetterPetitPlanet.GameTask.RhythmGame;

/// <summary>
/// OpenCV-based visual analyzer for rhythm game scene matching, Host/Player banner turn detection,
/// and Sobel-gradient pose classification (W/A/D). Works identically on live window captures and offline video frames.
/// </summary>
public sealed class RhythmVisionAnalyzer : IDisposable
{
    private static readonly RhythmRoi TurnBannerRoi = new(0.42, 0.25, 0.16, 0.11);
    private static readonly RhythmRoi HostPoseRoi = new(0.43, 0.36, 0.14, 0.25);
    private static readonly RhythmRoi HostPreviewRoi = new(0.40, 0.24, 0.20, 0.39);

    private readonly RhythmRoi _sceneRoi;
    private readonly double _sceneThreshold;
    private readonly Mat _sceneTemplate;
    private readonly Mat? _bannerHost;
    private readonly Mat? _bannerPlayer;
    private readonly Mat? _poseCommon;
    private readonly Dictionary<RhythmCueKind, (Mat Disc, double Norm)>? _poseTemplates;
    private bool _disposed;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    public RhythmVisionAnalyzer(string visionDirectory, RhythmRoi sceneRoi, double sceneThreshold)
    {
        if (string.IsNullOrWhiteSpace(visionDirectory) || !Directory.Exists(visionDirectory))
            throw new DirectoryNotFoundException($"音游视觉模板目录不存在: {visionDirectory}");

        _sceneRoi = sceneRoi;
        _sceneThreshold = sceneThreshold;

        var scenePath = Path.Combine(visionDirectory, "scene_buttons.png");
        _sceneTemplate = TryLoadGray(scenePath)
            ?? throw new InvalidDataException($"无法读取场景模板: {scenePath}");

        _bannerHost = TryLoadGray(Path.Combine(visionDirectory, "banner_host.png"));
        _bannerPlayer = TryLoadGray(Path.Combine(visionDirectory, "banner_player.png"));

        var pA = TryLoadPose(Path.Combine(visionDirectory, "pose_A.png"));
        var pW = TryLoadPose(Path.Combine(visionDirectory, "pose_W.png"));
        var pD = TryLoadPose(Path.Combine(visionDirectory, "pose_D.png"));

        if (pA is not null && pW is not null && pD is not null)
        {
            _poseCommon = new Mat();
            using var sumAW = new Mat();
            Cv2.Add(pA, pW, sumAW);
            Cv2.Add(sumAW, pD, _poseCommon);
            _poseCommon *= (1.0 / 3.0);

            _poseTemplates = new Dictionary<RhythmCueKind, (Mat, double)>();
            foreach (var (kind, mat) in new[] { (RhythmCueKind.A, pA), (RhythmCueKind.W, pW), (RhythmCueKind.D, pD) })
            {
                var disc = new Mat();
                Cv2.Subtract(mat, _poseCommon, disc);
                _poseTemplates[kind] = (disc, Cv2.Norm(disc));
                mat.Dispose();
            }
        }
        else
        {
            pA?.Dispose();
            pW?.Dispose();
            pD?.Dispose();
        }
    }

    public bool HasTurnBanners => _bannerHost is not null && _bannerPlayer is not null;
    public bool HasPoseTemplates => _poseTemplates is not null && _poseCommon is not null;

    private static Mat? TryLoadGray(string path)
    {
        if (!File.Exists(path)) return null;
        var mat = Cv2.ImRead(path, ImreadModes.Grayscale);
        if (mat.Empty()) { mat.Dispose(); return null; }
        return mat;
    }

    private static Mat? TryLoadPose(string path)
    {
        using var gray = TryLoadGray(path);
        if (gray is null) return null;
        var f = new Mat();
        gray.ConvertTo(f, MatType.CV_32FC1, 4.0);
        return f;
    }

    /// <summary>
    /// Captures the minimal bounding ROI from the target window client area and analyzes it.
    /// </summary>
    public RhythmVisionFrame CaptureFromWindow(IntPtr hwnd, double clockSeconds, bool encodePreview = true)
    {
        if (_disposed) return new(new(false, "视觉分析器已释放", 0), null);
        if (hwnd == IntPtr.Zero) return new(new(false, "未检测到目标窗口", 0), null);
        if (!GetClientRect(hwnd, out var rect)) return new(new(false, "无法读取窗口尺寸", 0), null);

        var point = new NativePoint();
        if (!ClientToScreen(hwnd, ref point)) return new(new(false, "无法读取窗口屏幕坐标", 0), null);

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width < 100 || height < 100) return new(new(false, "窗口尺寸过小", 0), null);

        bool hasExtended = HasTurnBanners || HasPoseTemplates;
        double capX = hasExtended ? Math.Min(_sceneRoi.X, HostPreviewRoi.X) : _sceneRoi.X;
        double capY = hasExtended ? Math.Min(_sceneRoi.Y, HostPreviewRoi.Y) : _sceneRoi.Y;
        double capR = hasExtended ? Math.Max(_sceneRoi.X + _sceneRoi.Width, HostPreviewRoi.X + HostPreviewRoi.Width) : _sceneRoi.X + _sceneRoi.Width;
        double capB = hasExtended ? Math.Max(_sceneRoi.Y + _sceneRoi.Height, HostPreviewRoi.Y + HostPreviewRoi.Height) : _sceneRoi.Y + _sceneRoi.Height;

        using var fullBgr = BetterPetitPlanet.GameTask.Common.AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
        if (fullBgr is null || fullBgr.Empty())
            return new(new(false, "共享捕获通道暂无可用画面", 0), null);

        int cropX = Math.Clamp((int)(fullBgr.Width * capX), 0, fullBgr.Width - 1);
        int cropY = Math.Clamp((int)(fullBgr.Height * capY), 0, fullBgr.Height - 1);
        int cropW = Math.Clamp(Math.Max(1, (int)(fullBgr.Width * (capR - capX))), 1, fullBgr.Width - cropX);
        int cropH = Math.Clamp(Math.Max(1, (int)(fullBgr.Height * (capB - capY))), 1, fullBgr.Height - cropY);

        using var roiView = new Mat(fullBgr, new Rect(cropX, cropY, cropW, cropH));
        using var bgrCrop = roiView.Clone();
        return AnalyzeCroppedBgr(bgrCrop, capX, capY, capR, capB, clockSeconds, encodePreview);
    }

    /// <summary>
    /// Analyzes a full BGR frame (e.g. from offline video playback or WGC frame capture).
    /// </summary>
    public RhythmVisionFrame AnalyzeFullFrame(Mat fullBgrFrame, double clockSeconds, bool encodePreview = false)
    {
        if (_disposed) return new(new(false, "视觉分析器已释放", 0), null);
        if (fullBgrFrame.Empty()) return new(new(false, "空画面", 0), null);
        return AnalyzeCroppedBgr(fullBgrFrame, 0.0, 0.0, 1.0, 1.0, clockSeconds, encodePreview);
    }

    private RhythmVisionFrame AnalyzeCroppedBgr(
        Mat croppedBgr,
        double capX,
        double capY,
        double capR,
        double capB,
        double clockSeconds,
        bool encodePreview)
    {
        if (croppedBgr.Empty()) return new(new(false, "空画面", 0), null);

        using var fullGray = new Mat();
        if (croppedBgr.Channels() == 4)
            Cv2.CvtColor(croppedBgr, fullGray, ColorConversionCodes.BGRA2GRAY);
        else if (croppedBgr.Channels() == 3)
            Cv2.CvtColor(croppedBgr, fullGray, ColorConversionCodes.BGR2GRAY);
        else
            croppedBgr.CopyTo(fullGray);

        Rect SubRect(double nx, double ny, double nw, double nh)
        {
            int x = Math.Clamp((int)((nx - capX) / (capR - capX) * fullGray.Width), 0, fullGray.Width - 1);
            int y = Math.Clamp((int)((ny - capY) / (capB - capY) * fullGray.Height), 0, fullGray.Height - 1);
            int w = Math.Clamp((int)(nw / (capR - capX) * fullGray.Width), 1, fullGray.Width - x);
            int h = Math.Clamp((int)(nh / (capB - capY) * fullGray.Height), 1, fullGray.Height - y);
            return new Rect(x, y, w, h);
        }

        using var btnMat = new Mat(fullGray, SubRect(_sceneRoi.X, _sceneRoi.Y, _sceneRoi.Width, _sceneRoi.Height));
        var state = EvaluateSceneGray(btnMat);
        bool hasExtendedPreview = HasTurnBanners || HasPoseTemplates;

        if (!state.IsGameScene)
        {
            byte[]? waitingPreview = null;
            if (encodePreview)
            {
                waitingPreview = hasExtendedPreview
                    ? EncodeHostPreviewPng(croppedBgr, SubRect, state, RhythmTurnState.Unknown, null)
                    : EncodeGrayPreviewPng(btnMat);
            }
            return new(state, waitingPreview);
        }

        var turn = RhythmTurnState.Unknown;
        double hostScore = 0;
        double ygRatio = 0;

        if (_bannerHost is not null && _bannerPlayer is not null)
        {
            var bRect = SubRect(TurnBannerRoi.X, TurnBannerRoi.Y, TurnBannerRoi.Width, TurnBannerRoi.Height);
            using var bColorRaw = new Mat(croppedBgr, bRect);
            using var bBgr = bColorRaw.Channels() == 4 ? new Mat() : null;
            if (bBgr is not null)
                Cv2.CvtColor(bColorRaw, bBgr, ColorConversionCodes.BGRA2BGR);

            using var bHsv = new Mat();
            Cv2.CvtColor(bBgr ?? bColorRaw, bHsv, ColorConversionCodes.BGR2HSV);
            using var ygMask = new Mat();
            Cv2.InRange(bHsv, new Scalar(22, 120, 180), new Scalar(55, 255, 255), ygMask);
            ygRatio = (double)Cv2.CountNonZero(ygMask) / Math.Max(1, ygMask.Rows * ygMask.Cols);

            using var bCrop = new Mat(fullGray, bRect);
            using var bResized = new Mat();
            Cv2.Resize(bCrop, bResized, _bannerHost.Size());
            using var rH = new Mat();
            Cv2.MatchTemplate(bResized, _bannerHost, rH, TemplateMatchModes.CCoeffNormed);
            var sh = rH.At<float>(0, 0);
            hostScore = float.IsFinite(sh) ? sh : 0;

            if (ygRatio >= 0.04) turn = RhythmTurnState.Player;
            else if (hostScore >= 0.35 && ygRatio < 0.02) turn = RhythmTurnState.Host;
        }

        RhythmGestureReading? gesture = null;
        if (_poseTemplates is not null && _poseCommon is not null)
        {
            using var hCrop = new Mat(fullGray, SubRect(HostPoseRoi.X, HostPoseRoi.Y, HostPoseRoi.Width, HostPoseRoi.Height));
            using var hResized = new Mat();
            Cv2.Resize(hCrop, hResized, new OpenCvSharp.Size(96, 128));
            using var gx = new Mat();
            using var gy = new Mat();
            using var mag = new Mat();
            using var blur = new Mat();
            using var zero = new Mat();

            Cv2.Sobel(hResized, gx, MatType.CV_32FC1, 1, 0, 3);
            Cv2.Sobel(hResized, gy, MatType.CV_32FC1, 0, 1, 3);
            Cv2.Magnitude(gx, gy, mag);
            Cv2.GaussianBlur(mag, blur, new OpenCvSharp.Size(5, 5), 0);
            Cv2.Subtract(blur, _poseCommon, zero);

            double zNorm = Cv2.Norm(zero);
            if (zNorm > 1e-6)
            {
                var bestKind = RhythmCueKind.W;
                double best = -2, second = -2;
                double scA = 0, scW = 0, scD = 0;

                foreach (var (k, (disc, dNorm)) in _poseTemplates)
                {
                    double sc = zero.Dot(disc) / (zNorm * dNorm + 1e-8);
                    if (k == RhythmCueKind.A) scA = sc;
                    else if (k == RhythmCueKind.W) scW = sc;
                    else if (k == RhythmCueKind.D) scD = sc;

                    if (sc > best) { second = best; best = sc; bestKind = k; }
                    else if (sc > second) { second = sc; }
                }

                gesture = new RhythmGestureReading(bestKind, best, best - second, clockSeconds, scA, scW, scD);
            }
        }

        byte[]? previewBytes = null;
        if (encodePreview)
        {
            previewBytes = hasExtendedPreview
                ? EncodeHostPreviewPng(croppedBgr, SubRect, state, turn, gesture)
                : EncodeGrayPreviewPng(btnMat);
        }

        return new(state, previewBytes, turn, gesture, hostScore, ygRatio);
    }

    private static byte[] EncodeGrayPreviewPng(Mat grayMat)
    {
        Cv2.ImEncode(".png", grayMat, out var bytes);
        return bytes;
    }

    private byte[] EncodeHostPreviewPng(
        Mat croppedBgr,
        Func<double, double, double, double, Rect> subRect,
        RhythmVisionState state,
        RhythmTurnState turn,
        RhythmGestureReading? gesture)
    {
        var previewRect = subRect(HostPreviewRoi.X, HostPreviewRoi.Y, HostPreviewRoi.Width, HostPreviewRoi.Height);
        using var rawCrop = new Mat(croppedBgr, previewRect);
        using var canvas = new Mat();
        if (rawCrop.Channels() == 4)
            Cv2.CvtColor(rawCrop, canvas, ColorConversionCodes.BGRA2BGR);
        else if (rawCrop.Channels() == 1)
            Cv2.CvtColor(rawCrop, canvas, ColorConversionCodes.GRAY2BGR);
        else
            rawCrop.CopyTo(canvas);

        Rect ToLocal(RhythmRoi roi)
        {
            var r = subRect(roi.X, roi.Y, roi.Width, roi.Height);
            int x = Math.Clamp(r.X - previewRect.X, 0, Math.Max(0, canvas.Width - 1));
            int y = Math.Clamp(r.Y - previewRect.Y, 0, Math.Max(0, canvas.Height - 1));
            int w = Math.Clamp(r.Width, 1, Math.Max(1, canvas.Width - x));
            int h = Math.Clamp(r.Height, 1, Math.Max(1, canvas.Height - y));
            return new Rect(x, y, w, h);
        }

        if (HasTurnBanners)
        {
            var bannerLocal = ToLocal(TurnBannerRoi);
            var bannerColor = !state.IsGameScene
                ? new Scalar(150, 150, 150)
                : turn switch
                {
                    RhythmTurnState.Host => new Scalar(45, 195, 255),
                    RhythmTurnState.Player => new Scalar(95, 220, 115),
                    _ => new Scalar(165, 165, 165)
                };
            Cv2.Rectangle(canvas, bannerLocal, bannerColor, 2);
        }

        if (HasPoseTemplates)
        {
            var poseLocal = ToLocal(HostPoseRoi);
            var poseColor = state.IsGameScene && gesture is not null
                ? new Scalar(255, 215, 64)
                : new Scalar(150, 150, 150);
            Cv2.Rectangle(canvas, poseLocal, poseColor, 2);
        }

        // Compact top/bottom HUD labels so the user can directly verify turn & gesture readout
        string topLabel = !state.IsGameScene
            ? "WAIT SCENE"
            : turn switch
            {
                RhythmTurnState.Host => "TURN: HOST",
                RhythmTurnState.Player => "TURN: PLAYER",
                _ => "SCENE LOCKED"
            };
        DrawBadge(canvas, topLabel, new OpenCvSharp.Point(6, 18),
            turn == RhythmTurnState.Host ? new Scalar(45, 195, 255)
            : turn == RhythmTurnState.Player ? new Scalar(95, 220, 115)
            : new Scalar(220, 220, 220));

        if (state.IsGameScene && gesture is not null)
        {
            string poseLabel = $"POSE: {gesture.Kind} ({gesture.Score:F2} m={gesture.Margin:F2})";
            DrawBadge(canvas, poseLabel, new OpenCvSharp.Point(6, Math.Max(36, canvas.Height - 8)),
                new Scalar(255, 225, 80));
        }

        Cv2.ImEncode(".png", canvas, out var bytes);
        return bytes;
    }

    private static void DrawBadge(Mat canvas, string text, OpenCvSharp.Point baselineOrigin, Scalar textColor)
    {
        var size = Cv2.GetTextSize(text, HersheyFonts.HersheySimplex, 0.45, 1, out int baseline);
        int bgX = Math.Max(0, baselineOrigin.X - 4);
        int bgY = Math.Max(0, baselineOrigin.Y - size.Height - 4);
        int bgW = Math.Min(canvas.Width - bgX, size.Width + 8);
        int bgH = Math.Min(canvas.Height - bgY, size.Height + baseline + 8);
        if (bgW > 0 && bgH > 0)
        {
            Cv2.Rectangle(canvas, new Rect(bgX, bgY, bgW, bgH), new Scalar(18, 22, 28), -1);
        }
        Cv2.PutText(canvas, text, baselineOrigin, HersheyFonts.HersheySimplex, 0.45, textColor, 1, LineTypes.AntiAlias);
    }

    private RhythmVisionState EvaluateSceneGray(Mat grayRoi)
    {
        if (grayRoi.Empty()) return new(false, "空画面", 0);
        using var resized = new Mat();
        Cv2.Resize(grayRoi, resized, _sceneTemplate.Size());
        using var result = new Mat();
        Cv2.MatchTemplate(resized, _sceneTemplate, result, TemplateMatchModes.CCoeffNormed);
        double score = Math.Clamp(result.At<float>(0, 0), 0, 1);
        if (!double.IsFinite(score)) score = 0;
        bool matched = score >= _sceneThreshold;
        return new(matched, matched ? "节奏场景已锁定" : "等待节奏游戏场景", score);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sceneTemplate.Dispose();
        _bannerHost?.Dispose();
        _bannerPlayer?.Dispose();
        _poseCommon?.Dispose();
        if (_poseTemplates is not null)
        {
            foreach (var (_, (disc, _)) in _poseTemplates)
                disc.Dispose();
        }
    }
}
