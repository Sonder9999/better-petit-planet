using System;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.MapScanner;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public readonly record struct StaminaWarningResult(
    bool HasTopDarkToast,
    bool IsPouchEmptyIcon,
    bool IsNoFoodToast,
    double ToastDarkRatio,
    int RedZeroPixels1080p,
    double NoFoodMatchScore);

/// <summary>
/// Stamina-zero (Z-key red "0") and top "no food" dark toast detector (ported from lab SDD #04).
/// </summary>
public static class StaminaWarningDetector
{
    public static readonly FishingNormalizedRect TopToastRoi = new(0.370, 0.220, 0.630, 0.285);
    public static readonly FishingNormalizedRect StaminaZeroTextRoi = new(0.785, 0.770, 0.822, 0.825);

    private static readonly Lazy<Mat?> NoFoodTemplate = new(() =>
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Common", "Templates", "stamina", "NoFood.png");
        if (!File.Exists(path))
            return null;
        var mat = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
        return mat.Empty() ? null : mat;
    });

    public static StaminaWarningResult Detect(Mat bgr)
    {
        if (bgr is null || bgr.Empty())
            return default;

        double scale = FishingNormalizedRect.AreaScaleFrom1080p(bgr.Width, bgr.Height);

        using var toastRoi = TopToastRoi.CropView(bgr, out _);
        using var toastHsv = new Mat();
        Cv2.CvtColor(toastRoi, toastHsv, ColorConversionCodes.BGR2HSV);
        using var darkMask = new Mat();
        Cv2.InRange(toastHsv, new Scalar(0, 0, 15), new Scalar(180, 75, 85), darkMask);
        double darkRatio = Cv2.CountNonZero(darkMask) / (double)Math.Max(1, toastRoi.Width * toastRoi.Height);
        bool hasTopDarkToast = darkRatio >= 0.42;

        double noFoodScore = 0.0;
        bool isNoFoodToast = false;
        if (hasTopDarkToast && NoFoodTemplate.Value is { } tpl)
        {
            // Search the whole banner: the text shifts with the length of the toast.
            using var gray = new Mat();
            Cv2.CvtColor(toastRoi, gray, ColorConversionCodes.BGR2GRAY);
            var targetRect = TopToastRoi.ToPixelRect(1920, 1080);
            Cv2.Resize(gray, gray, new Size(targetRect.Width, targetRect.Height));
            Cv2.Threshold(gray, gray, 175, 255, ThresholdTypes.Binary);
            if (gray.Width >= tpl.Width && gray.Height >= tpl.Height)
            {
                using var scores = new Mat();
                Cv2.MatchTemplate(gray, tpl, scores, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(scores, out _, out noFoodScore, out _, out _);
                isNoFoodToast = noFoodScore >= 0.72;
            }
        }

        using var zeroRoi = StaminaZeroTextRoi.CropView(bgr, out _);
        using var zeroHsv = new Mat();
        Cv2.CvtColor(zeroRoi, zeroHsv, ColorConversionCodes.BGR2HSV);
        using var red1 = new Mat();
        using var red2 = new Mat();
        using var redMask = new Mat();
        Cv2.InRange(zeroHsv, new Scalar(0, 140, 130), new Scalar(14, 255, 255), red1);
        Cv2.InRange(zeroHsv, new Scalar(168, 140, 130), new Scalar(180, 255, 255), red2);
        Cv2.BitwiseOr(red1, red2, redMask);
        int redZeroPx = (int)Math.Round(Cv2.CountNonZero(redMask) / scale);

        return new StaminaWarningResult(
            HasTopDarkToast: hasTopDarkToast,
            IsPouchEmptyIcon: redZeroPx >= 45 && HasZeroGlyph(redMask, Math.Sqrt(scale)),
            IsNoFoodToast: isNoFoodToast,
            ToastDarkRatio: Math.Round(darkRatio, 3),
            RedZeroPixels1080p: redZeroPx,
            NoFoodMatchScore: Math.Round(noFoodScore, 3));
    }

    private static bool HasZeroGlyph(Mat redMask, double lengthScale)
    {
        Cv2.FindContours(redMask, out Point[][] contours, out HierarchyIndex[] hierarchy,
            RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
        for (int i = 0; i < contours.Length; i++)
        {
            int parent = hierarchy[i].Parent;
            if (parent < 0)
                continue;

            Rect glyph = Cv2.BoundingRect(contours[parent]);
            Rect hole = Cv2.BoundingRect(contours[i]);
            if (glyph.Height / lengthScale is >= 19 and <= 32 &&
                glyph.Width / (double)glyph.Height is >= 0.53 and <= 0.86 &&
                hole.Height >= 0.58 * glyph.Height && hole.Width >= 0.37 * glyph.Width &&
                Math.Abs(hole.Y + hole.Height / 2.0 - (glyph.Y + glyph.Height / 2.0)) <= 0.14 * glyph.Height)
                return true;
        }
        return false;
    }
}

public readonly record struct SprintResult(
    bool IsSprintHighlighted,
    int YellowHaloPixels1080p);

/// <summary>
/// Bottom-right sprint halo state detector (ported from lab SDD #03).
/// Detection-only: does not toggle sprint/walk automatically.
/// </summary>
public static class SprintDetector
{
    public static readonly FishingNormalizedRect SprintRoi = new(0.935, 0.895, 0.980, 0.975);

    public static SprintResult Detect(Mat bgr)
    {
        if (bgr is null || bgr.Empty())
            return default;

        double scale = FishingNormalizedRect.AreaScaleFrom1080p(bgr.Width, bgr.Height);
        using var roi = SprintRoi.CropView(bgr, out _);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(18, 95, 175), new Scalar(38, 255, 255), mask);
        int px1080 = (int)Math.Round(Cv2.CountNonZero(mask) / scale);

        bool isSprint = px1080 is >= 220 and <= 3500;
        return new SprintResult(isSprint, px1080);
    }
}

public readonly record struct JumpPromptResult(bool CanJump, int YellowPixels1080p);

/// <summary>
/// Yellow Space jump-prompt detector above the Tab tool icon (ported from lab SDD #11).
/// </summary>
public static class JumpPromptDetector
{
    public static readonly FishingNormalizedRect JumpRoi = FishingNormalizedRect.From1080p(1767, 632, 1899, 750);
    private static readonly FishingNormalizedRect RunnerRoi = FishingNormalizedRect.From1080p(1813, 675, 1855, 709);
    private static readonly FishingNormalizedRect SpaceStroke = FishingNormalizedRect.From1080p(1815, 754, 1854, 759);
    private static readonly FishingNormalizedRect SpaceInterior = FishingNormalizedRect.From1080p(1820, 744, 1849, 752);

    public static JumpPromptResult Detect(Mat bgr)
    {
        if (bgr is null || bgr.Empty())
            return default;

        using var hsv = new Mat();
        using var mask = new Mat();
        int yellow = Count(bgr, JumpRoi, new Scalar(18, 135, 155), new Scalar(38, 255, 255), hsv, mask);
        double scale = FishingNormalizedRect.AreaScaleFrom1080p(bgr.Width, bgr.Height);
        int yellow1080p = (int)Math.Round(yellow / scale);
        if (yellow1080p is < 5200 or > 13800)
            return new JumpPromptResult(false, yellow1080p);

        var creamLower = new Scalar(13, 4, 187);
        var creamUpper = new Scalar(45, 122, 255);
        double runner = Count(bgr, RunnerRoi, creamLower, creamUpper, hsv, mask) / scale;
        double stroke = Count(bgr, SpaceStroke, creamLower, creamUpper, hsv, mask) / scale;
        double interior = Count(bgr, SpaceInterior, new Scalar(8, 25, 20), new Scalar(44, 240, 125), hsv, mask) / scale;
        return new JumpPromptResult(runner >= 420 && stroke >= 92 && interior >= 130, yellow1080p);
    }

    private static int Count(Mat bgr, FishingNormalizedRect region, Scalar lower, Scalar upper, Mat hsv, Mat mask)
    {
        using var patch = region.CropView(bgr, out _);
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, lower, upper, mask);
        return Cv2.CountNonZero(mask);
    }
}

public enum GameSceneState
{
    Unknown,
    WorldPlayable,
    ToolWheelOpen,
    DialogueOrNewSpecies,
    MenuOrConfig,
    WorldMap
}

public readonly record struct SceneStateResult(
    GameSceneState State,
    double DialogueBoxRatio,
    bool HasTopHud);

/// <summary>
/// Scene state detector distinguishing WorldPlayable / ToolWheelOpen / DialogueOrNewSpecies / MenuOrConfig (ported from lab SDD #05).
/// </summary>
public static class SceneStateDetector
{
    public static readonly FishingNormalizedRect DialogueRoi = FishingNormalizedRect.From1080p(600, 820, 1320, 1015);
    // Single-line / bottom-anchored new-species catch dialogue boxes sit lower on scaled viewports (normY 0.88..0.98).
    private static readonly FishingNormalizedRect LowerDialogueBandRoi = new(0.3125, 0.885, 0.6875, 0.975);
    public static readonly FishingNormalizedRect TopLeftHudRoi = FishingNormalizedRect.From1080p(45, 12, 91, 92);
    private static readonly FishingNormalizedRect[] TopRightHud =
    [
        FishingNormalizedRect.From1080p(1497, 12, 1539, 70),
        FishingNormalizedRect.From1080p(1589, 10, 1640, 77),
        FishingNormalizedRect.From1080p(1696, 8, 1747, 75),
        FishingNormalizedRect.From1080p(1801, 8, 1854, 75),
    ];
    private static readonly Scalar GoldLower = new(9, 85, 150);
    private static readonly Scalar GoldUpper = new(42, 255, 255);

    public static SceneStateResult Detect(Mat bgr, ToolWheelResult wheel)
    {
        if (bgr is null || bgr.Empty())
            return default;

        using var scaled = new Mat();
        Cv2.Resize(bgr, scaled, new Size(960, 540), interpolation: InterpolationFlags.Linear);
        using var hsv = new Mat();
        Cv2.CvtColor(scaled, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();

        bool hasTopHud = Ratio(hsv, TopLeftHudRoi, GoldLower, GoldUpper, mask) >= 0.18 &&
            TopRightHud.Count(roi => Ratio(hsv, roi, GoldLower, GoldUpper, mask) >= 0.12) >= 3;
        double dialogueRatio = Ratio(hsv, DialogueRoi, new Scalar(14, 9, 200), new Scalar(37, 65, 255), mask);
        double lowerDialogueRatio = Ratio(hsv, LowerDialogueBandRoi, new Scalar(14, 9, 200), new Scalar(37, 65, 255), mask);
        double effectiveDialogueRatio = Math.Max(dialogueRatio, lowerDialogueRatio);

        // Opening the Tab tool wheel hides the top-right world HUD icons (F1..E); requiring !hasTopHud
        // prevents bright sunlit snow around the character from ever misclassifying WorldPlayable as ToolWheelOpen.
        if (!hasTopHud && wheel.IsOpen)
            return new SceneStateResult(GameSceneState.ToolWheelOpen, Math.Round(effectiveDialogueRatio, 3), hasTopHud);
        if (!hasTopHud && MapUiInspector.InspectMapControls(scaled, hsv).IsMap)
            return new SceneStateResult(GameSceneState.WorldMap, Math.Round(effectiveDialogueRatio, 3), false);
        // Check large menu/task panels BEFORE dialogue box: task/menu screens have a full-height cream panel
        // covering DialogueRoi (ratio=100%), whereas actual dialogue boxes have height < 65px at 480x270.
        if (!hasTopHud && HasMenuPanel(scaled))
            return new SceneStateResult(GameSceneState.MenuOrConfig, Math.Round(effectiveDialogueRatio, 3), hasTopHud);
        if (!hasTopHud && effectiveDialogueRatio >= 0.78 && effectiveDialogueRatio < 0.995)
            return new SceneStateResult(GameSceneState.DialogueOrNewSpecies, Math.Round(effectiveDialogueRatio, 3), hasTopHud);

        return new SceneStateResult(
            hasTopHud ? GameSceneState.WorldPlayable : GameSceneState.Unknown,
            Math.Round(effectiveDialogueRatio, 3),
            hasTopHud);
    }

    // A two-line rare catch card exceeds the normal menu panel height threshold.
    // Only the fishing settlement handler may use this narrower exception.
    internal static bool IsCatchCard(Mat frame, SceneStateResult scene)
    {
        if (scene.State != GameSceneState.MenuOrConfig || scene.HasTopHud || scene.DialogueBoxRatio < .78)
            return false;
        using var scaled = new Mat();
        Cv2.Resize(frame, scaled, new Size(480, 270));
        using var hsv = new Mat();
        Cv2.CvtColor(scaled, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        double Cream(FishingNormalizedRect roi) =>
            Ratio(hsv, roi, new Scalar(14, 9, 200), new Scalar(37, 65, 255), mask);
        return Cream(new(.31, .71, .69, .76)) > .8 && Cream(DialogueRoi) is >= .78 and < .99 &&
            Cream(new(.31, .60, .69, .68)) < .25 &&
            Cream(new(.16, .80, .23, .91)) < .25 && Cream(new(.77, .80, .84, .91)) < .25;
    }

    private static bool HasMenuPanel(Mat frame)
    {
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(480, 270));
        using var hsv = new Mat();
        using var gray = new Mat();
        Cv2.CvtColor(small, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        using var localRange = new Mat();
        using var gradientKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(gray, localRange, MorphTypes.Gradient, gradientKernel);
        using var flat = new Mat();
        Cv2.InRange(localRange, Scalar.All(0), Scalar.All(20), flat);

        return FindPanel(hsv, flat, new Scalar(10, 4, 160), new Scalar(45, 107, 255), dark: false) ||
            FindPanel(hsv, flat, new Scalar(0, 0, 28), new Scalar(180, 88, 98), dark: true);
    }

    private static bool FindPanel(Mat hsv, Mat flat, Scalar lower, Scalar upper, bool dark)
    {
        using var pixels = new Mat();
        Cv2.InRange(hsv, lower, upper, pixels);
        Cv2.BitwiseAnd(pixels, flat, pixels);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9));
        using var joined = new Mat();
        Cv2.MorphologyEx(pixels, joined, MorphTypes.Close, kernel);
        Cv2.FindContours(joined, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (Point[] contour in contours)
        {
            Rect box = Cv2.BoundingRect(contour);
            bool panelSize = box.Width >= 80 && box.Height >= 65 && (!dark || box.Width <= box.Height * 3.2);
            bool darkToolbar = dark && box.Width >= hsv.Width * 0.75 && box.Height >= 24;
            if ((!panelSize && !darkToolbar) || box.Width * box.Height >= hsv.Width * hsv.Height * 0.94 ||
                Cv2.ContourArea(contour) < box.Width * box.Height * (darkToolbar ? 0.60 : 0.69))
                continue;

            using var shape = new Mat(joined, box);
            if (dark && !darkToolbar && !HasStraightSides(shape))
                continue;

            using var interior = new Mat(pixels, box);
            if (Cv2.CountNonZero(interior) >= box.Width * box.Height * 0.62)
                return true;
        }

        return false;
    }

    private static bool HasStraightSides(Mat shape)
    {
        const int inset = 5;
        if (shape.Width <= inset * 2 || shape.Height <= inset * 2)
            return false;
        using var top = shape.Row(inset);
        using var bottom = shape.Row(shape.Height - inset - 1);
        using var left = shape.Col(inset);
        using var right = shape.Col(shape.Width - inset - 1);
        return Cv2.CountNonZero(top) >= shape.Width * 0.62 && Cv2.CountNonZero(bottom) >= shape.Width * 0.62 &&
            Cv2.CountNonZero(left) >= shape.Height * 0.62 && Cv2.CountNonZero(right) >= shape.Height * 0.62;
    }

    private static double Ratio(Mat hsv, FishingNormalizedRect region, Scalar lower, Scalar upper, Mat mask)
    {
        using var patch = region.CropView(hsv, out _);
        Cv2.InRange(patch, lower, upper, mask);
        return Cv2.CountNonZero(mask) / (double)Math.Max(1, patch.Width * patch.Height);
    }
}

public readonly record struct MultiplayerResult(
    bool IsMultiplayerActive,
    double DarkBannerRatio);

/// <summary>
/// Top-left multiplayer banner detector (ported from lab SDD #06).
/// </summary>
public static class MultiplayerDetector
{
    public static readonly FishingNormalizedRect MultiplayerBannerRoi = new(0.240, 0.025, 0.340, 0.085);

    public static MultiplayerResult Detect(Mat bgr)
    {
        if (bgr is null || bgr.Empty())
            return default;

        using var roi = MultiplayerBannerRoi.CropView(bgr, out _);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);
        using var darkMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 15), new Scalar(180, 90, 95), darkMask);
        double ratio = Cv2.CountNonZero(darkMask) / (double)Math.Max(1, roi.Width * roi.Height);
        return new MultiplayerResult(ratio >= 0.55, Math.Round(ratio, 3));
    }
}
