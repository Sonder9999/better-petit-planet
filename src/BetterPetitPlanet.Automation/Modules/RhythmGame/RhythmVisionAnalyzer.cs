using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception;
using OpenCvSharp;
using Rectangle = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

internal sealed class RhythmVisionAnalyzer : IDisposable
{
    internal static readonly AnchoredRect SceneRegion = new(.35, .81, .31, .13, AnchorMode.Center16x9);
    internal static readonly AnchoredRect TurnBannerRegion = new(.42, .25, .16, .11, AnchorMode.Center16x9);
    internal static readonly AnchoredRect HostGestureRegion = new(.43, .36, .14, .25, AnchorMode.Center16x9);
    internal static readonly AnchoredRect PreviewRegion = new(.40, .24, .20, .39, AnchorMode.Center16x9);
    private static readonly Size PoseSize = new(96, 128);

    private readonly Mat _scene = new();
    private readonly Mat _hostBanner = new();
    private readonly Mat _poseCommon = new();
    private readonly Dictionary<RhythmCueKind, (Mat Difference, double Norm)> _poses = [];

    public RhythmVisionAnalyzer(AppPathResolver paths, string locale)
    {
        var snapshot = paths.GetDataSnapshot(refresh: true);
        try
        {
            using var scene = Load(snapshot, locale, "scene_buttons");
            scene.CopyTo(_scene);
            using var banner = TryLoad(snapshot, locale, "banner_host", includeCommon: false);
            banner?.CopyTo(_hostBanner);

            using var poseA = LoadPose(snapshot, locale, RhythmCueKind.A);
            using var poseW = LoadPose(snapshot, locale, RhythmCueKind.W);
            using var poseD = LoadPose(snapshot, locale, RhythmCueKind.D);
            using var sum = new Mat();
            Cv2.Add(poseA, poseW, sum);
            Cv2.Add(sum, poseD, _poseCommon);
            _poseCommon.ConvertTo(_poseCommon, MatType.CV_32FC1, 1d / 3);
            AddPose(RhythmCueKind.A, poseA);
            AddPose(RhythmCueKind.W, poseW);
            AddPose(RhythmCueKind.D, poseD);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public RhythmVisionFrame Read(CaptureFrameRef frame, double seconds, double defaultSceneThreshold, VisionThresholds thresholds)
    {
        var preview = frame.CaptureROI(PreviewRegion);
        var scene = frame.CaptureROI(SceneRegion);
        if (preview is null || scene is null || preview.Info != frame.Info || scene.Info != frame.Info)
            return new(new(false, 0));

        var banner = LocalBounds(TurnBannerRegion, preview);
        var pose = LocalBounds(HostGestureRegion, preview);
        var snapshot = new RhythmPreview(preview, banner, pose);
        var state = ReadScene(scene, thresholds, defaultSceneThreshold);
        if (!state.IsGameScene || banner.IsEmpty || pose.IsEmpty)
            return new(state, snapshot);

        using var bgr = CapturedPixels.ToBGR(preview);
        using var bannerImage = new Mat(bgr, ToCvRect(banner));
        var (turn, hostScore, colorRatio) = ReadTurn(bannerImage, thresholds);
        using var gesture = new Mat(bgr, ToCvRect(pose));
        return new(state, snapshot, turn, ReadGesture(gesture, seconds), hostScore, colorRatio);
    }

    public static bool ConfirmsReplay(RhythmVisionFrame? observation, CaptureFrameInfo authorizingFrame) =>
        observation is { HasConfirmedPlayerTurn: true, Preview: { } preview } && preview.Image.Info == authorizingFrame;

    private RhythmVisionState ReadScene(CaptureFrame scene, VisionThresholds thresholds, double defaultSceneThreshold)
    {
        using var buttons = CapturedPixels.ToBGR(scene);
        using var gray = new Mat();
        Cv2.CvtColor(buttons, gray, ColorConversionCodes.BGR2GRAY);
        double score = Match(gray, _scene);
        return new(score >= thresholds.Number("rhythm.scene", defaultSceneThreshold, .1), score);
    }

    private (RhythmTurnState Turn, double HostScore, double PlayerRatio) ReadTurn(Mat bannerImage, VisionThresholds thresholds)
    {
        using var hsv = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(bannerImage, hsv, ColorConversionCodes.BGR2HSV);
        var (lower, upper) = thresholds.Color("rhythm.playerBanner", new(22, 120, 180), new(55, 255, 255));
        Cv2.InRange(hsv, lower, upper, mask);
        double colorRatio = Cv2.CountNonZero(mask) / (double)mask.Total();

        double hostScore = 0;
        if (!_hostBanner.Empty())
        {
            using var bannerGray = new Mat();
            Cv2.CvtColor(bannerImage, bannerGray, ColorConversionCodes.BGR2GRAY);
            hostScore = Match(bannerGray, _hostBanner);
        }
        var turn = colorRatio > 0 && colorRatio >= thresholds.Number("rhythm.playerRatio", .04) ? RhythmTurnState.Player :
            hostScore > 0 && hostScore >= thresholds.Number("rhythm.hostScore", .35) &&
            colorRatio < thresholds.Number("rhythm.hostMaxPlayerRatio", .02) ? RhythmTurnState.Host : RhythmTurnState.Unknown;

        return (turn, hostScore, colorRatio);
    }

    public void Dispose()
    {
        _scene.Dispose();
        _hostBanner.Dispose();
        _poseCommon.Dispose();
        foreach (var (difference, _) in _poses.Values)
            difference.Dispose();
        _poses.Clear();
    }

    private void AddPose(RhythmCueKind kind, Mat template)
    {
        using var difference = new Mat();
        Cv2.Subtract(template, _poseCommon, difference);
        double norm = Cv2.Norm(difference);
        _poses.Add(kind, (difference.Clone(), norm));
    }

    private RhythmGestureReading? ReadGesture(Mat bgr, double seconds)
    {
        using var gray = new Mat();
        using var resized = new Mat();
        using var gx = new Mat();
        using var gy = new Mat();
        using var magnitude = new Mat();
        using var blurred = new Mat();
        using var residual = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Resize(gray, resized, PoseSize);
        Cv2.Sobel(resized, gx, MatType.CV_32FC1, 1, 0, 3);
        Cv2.Sobel(resized, gy, MatType.CV_32FC1, 0, 1, 3);
        Cv2.Magnitude(gx, gy, magnitude);
        Cv2.GaussianBlur(magnitude, blurred, new(5, 5), 0);
        Cv2.Subtract(blurred, _poseCommon, residual);
        double norm = Cv2.Norm(residual);
        if (norm <= 1e-6)
            return null;

        double Score(RhythmCueKind kind)
        {
            var (difference, templateNorm) = _poses[kind];
            return residual.Dot(difference) / (norm * templateNorm + 1e-8);
        }
        double a = Score(RhythmCueKind.A);
        double w = Score(RhythmCueKind.W);
        double d = Score(RhythmCueKind.D);
        var scores = new[] { (RhythmCueKind.A, a), (RhythmCueKind.W, w), (RhythmCueKind.D, d) };
        Array.Sort(scores, static (left, right) => right.Item2.CompareTo(left.Item2));
        return new(scores[0].Item1, scores[0].Item2, scores[0].Item2 - scores[1].Item2, seconds, a, w, d);
    }

    private static Rect ToCvRect(Rectangle rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private static Rectangle LocalBounds(AnchoredRect region, CaptureFrame frame)
    {
        var bounds = Rectangle.Intersect(frame.SourceROI, CoordinateMapper.ToClientPixels(region, frame.ClientScreenRect.Size));
        if (!bounds.IsEmpty)
            bounds.Offset(-frame.SourceROI.X, -frame.SourceROI.Y);
        return bounds;
    }

    private static double Match(Mat gray, Mat template)
    {
        using var resized = new Mat();
        using var result = new Mat();
        Cv2.Resize(gray, resized, template.Size());
        Cv2.MatchTemplate(resized, template, result, TemplateMatchModes.CCoeffNormed);
        float score = result.At<float>(0, 0);
        return float.IsFinite(score) ? Math.Clamp(score, 0, 1) : 0;
    }

    private static Mat LoadPose(AppDataSnapshot snapshot, string locale, RhythmCueKind kind)
    {
        using var gray = Load(snapshot, locale, "pose_" + kind);
        using var resized = new Mat();
        using var converted = new Mat();
        Cv2.Resize(gray, resized, PoseSize);
        resized.ConvertTo(converted, MatType.CV_32FC1, 4);
        return converted.Clone();
    }

    private static Mat Load(AppDataSnapshot snapshot, string locale, string name) =>
        TryLoad(snapshot, locale, name) ?? throw new InvalidDataException("RhythmVisionTemplateUnavailable");

    private static Mat? TryLoad(AppDataSnapshot snapshot, string locale, string name, bool includeCommon = true)
    {
        foreach (string path in snapshot.TemplateCandidates(locale, "rhythm/" + name + ".png", includeCommon))
        {
            if (!File.Exists(path))
                continue;
            using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
            if (image.Empty())
                continue;
            Cv2.MeanStdDev(image, out _, out var deviation);
            if (deviation.Val0 >= 1)
                return image.Clone();
        }
        return null;
    }
}
