using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

internal static class ToolTypeParser
{
    public static FishingToolType Parse(string name) => name.Trim().ToLowerInvariant() switch
    {
        "fishingrod" => FishingToolType.FishingRod,
        "bugnet" => FishingToolType.BugNet,
        "beachclamp" => FishingToolType.BeachClamp,
        "axe" => FishingToolType.Axe,
        "pickaxe" => FishingToolType.Pickaxe,
        "shovel" => FishingToolType.Shovel,
        "wateringcan" => FishingToolType.WateringCan,
        "hands" => FishingToolType.Hands,
        "empty" => FishingToolType.Empty,
        _ => FishingToolType.Unknown
    };
}

/// <summary>
/// Detects currently equipped tool via bottom-right Tab badge + tool/action icons.
/// </summary>
public sealed class CurrentToolDetector
{
    public static readonly FishingNormalizedRect TabSearchRoi = FishingNormalizedRect.From1080p(1798, 898, 1856, 925);
    public static readonly FishingNormalizedRect IconSearchRoi = FishingNormalizedRect.From1080p(1790, 815, 1868, 898);
    public static readonly FishingNormalizedRect ActionSearchRoi = FishingNormalizedRect.From1080p(1693, 969, 1768, 1036);
    public static readonly FishingNormalizedRect ActionFallbackRoi = FishingNormalizedRect.From1080p(1680, 910, 1895, 1065);

    private readonly Mat _tabTpl;
    private readonly (FishingToolType Tool, ToolTemplateEntry Entry)[] _tools;

    public static bool IsNonFishingTool(FishingToolType tool) => tool is
        FishingToolType.BugNet or
        FishingToolType.BeachClamp or
        FishingToolType.Axe or
        FishingToolType.Pickaxe or
        FishingToolType.Shovel or
        FishingToolType.WateringCan or
        FishingToolType.Hands or
        FishingToolType.Empty;

    public CurrentToolDetector(FishingTemplateBank templates)
    {
        _tabTpl = templates.TabKeyGray;
        _tools = templates.Tools
            .Select(t => (Tool: ToolTypeParser.Parse(t.ToolName), Entry: t))
            .Where(x => x.Tool != FishingToolType.Unknown)
            .ToArray();
    }

    public CurrentToolResult Detect(Mat bgr)
    {
        if (bgr is null || bgr.Empty())
            return new CurrentToolResult();

        using Mat tabPatch = Read1080pGray(bgr, TabSearchRoi);
        double tabScore = MatchBest(tabPatch, _tabTpl);
        if (tabScore < 0.82)
        {
            // Fallback: even when Tab badge is hidden, detect non-fishing tool action/icon
            // in the bottom-right HUD (e.g. BeachClamp while running on the beach) so we
            // never misclassify it as a fishing reel wheel.
            return DetectNonFishingToolFallback(bgr);
        }

        using Mat iconPatch = Read1080pGray(bgr, IconSearchRoi);
        FishingToolType winnerTool = FishingToolType.Unknown;
        ToolTemplateEntry? winnerEntry = null;
        double bestScore = 0.0;
        double nextScore = 0.0;

        foreach (var (toolEnum, entry) in _tools)
        {
            double score = MatchBest(iconPatch, entry.IconGray);
            if (score > bestScore)
            {
                nextScore = bestScore;
                bestScore = score;
                winnerTool = toolEnum;
                winnerEntry = entry;
            }
            else if (score > nextScore)
            {
                nextScore = score;
            }
        }

        if (winnerEntry is null || bestScore < 0.72 || (bestScore - nextScore) < 0.12)
            return new CurrentToolResult(FishingToolType.Unknown, bestScore, true);

        if (bestScore < 0.85)
        {
            if (winnerEntry.ActionGray is null)
                return new CurrentToolResult(FishingToolType.Unknown, bestScore, true);
            using Mat actPatch = Read1080pGray(bgr, ActionSearchRoi);
            if (MatchBest(actPatch, winnerEntry.ActionGray) < 0.75)
                return new CurrentToolResult(FishingToolType.Unknown, bestScore, true);
        }

        return new CurrentToolResult(
            winnerTool,
            bestScore,
            true,
            winnerEntry.FileName,
            HasFishingActionUi: winnerTool == FishingToolType.FishingRod);
    }

    private CurrentToolResult DetectNonFishingToolFallback(Mat bgr)
    {
        using Mat fallbackPatch = Read1080pGray(bgr, ActionFallbackRoi);
        FishingToolType bestNonRod = FishingToolType.Unknown;
        ToolTemplateEntry? bestNonRodEntry = null;
        double bestNonRodScore = 0.0;
        ToolTemplateEntry? rodEntry = null;
        double rodScore = 0.0;

        foreach (var (toolEnum, entry) in _tools)
        {
            double score = MatchBest(fallbackPatch, entry.IconGray);
            if (entry.ActionGray is not null)
                score = Math.Max(score, MatchBest(fallbackPatch, entry.ActionGray));

            if (toolEnum == FishingToolType.FishingRod)
            {
                if (score > rodScore)
                {
                    rodScore = score;
                    rodEntry = entry;
                }
            }
            else if (IsNonFishingTool(toolEnum) && score > bestNonRodScore)
            {
                bestNonRodScore = score;
                bestNonRod = toolEnum;
                bestNonRodEntry = entry;
            }
        }

        if (bestNonRodEntry is not null && bestNonRodScore >= 0.70 && (bestNonRodScore - rodScore) >= 0.06)
        {
            return new CurrentToolResult(bestNonRod, bestNonRodScore, false, bestNonRodEntry.FileName, HasFishingActionUi: false);
        }

        // Bobber in water (Tab hidden): confirm bottom-right FishingRod action button is actually present
        // so opening chat, backpack, map, or menus (where bottom-right HUD disappears) never mimics WaitingBite.
        if (rodEntry is not null && rodScore >= 0.65 && (rodScore - bestNonRodScore) >= 0.06)
        {
            return new CurrentToolResult(FishingToolType.FishingRod, rodScore, false, rodEntry.FileName, HasFishingActionUi: true);
        }

        return new CurrentToolResult(FishingToolType.Unknown, 0.0, false, "", HasFishingActionUi: false);
    }

    private static Mat Read1080pGray(Mat bgr, FishingNormalizedRect roi)
    {
        using Mat crop = roi.CropView(bgr, out _);
        using Mat gray = new();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        var target = roi.ToPixelRect(1920, 1080);
        Mat resized = new();
        Cv2.Resize(gray, resized, new Size(target.Width, target.Height), 0, 0, InterpolationFlags.Linear);
        return resized;
    }

    private static double MatchBest(Mat patch, Mat tpl)
    {
        if (patch.Width < tpl.Width || patch.Height < tpl.Height)
            return 0.0;
        using Mat res = new();
        Cv2.MatchTemplate(patch, tpl, res, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(res, out _, out double maxVal);
        return maxVal;
    }
}

/// <summary>
/// Detects 9-slot circular Tab tool wheel state and dynamically matches slot icons (sunlit-snow hardened).
/// </summary>
public sealed class ToolWheelDetector : IDisposable
{
    public const int SlotCount = 9;
    private static readonly Size WheelSearchSize = new(56, 56);

    private readonly List<(FishingToolType Tool, (Mat ScaledMask, bool SelectedOnly)[] Entries)> _slotGroups = [];

    public ToolWheelDetector(FishingTemplateBank templates)
    {
        foreach (var (rawName, entries) in templates.WheelSlots)
        {
            var tool = ToolTypeParser.Parse(rawName);
            if (tool == FishingToolType.Unknown) continue;

            var scaled = new (Mat, bool)[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var src = entries[i].MaskGray;
                var dst = new Mat();
                Cv2.Resize(
                    src,
                    dst,
                    new Size(Math.Max(8, src.Width / 2), Math.Max(8, src.Height / 2)),
                    0, 0,
                    InterpolationFlags.Area);
                scaled[i] = (dst, entries[i].SelectedOnly);
            }
            _slotGroups.Add((tool, scaled));
        }
    }

    public static (int X, int Y) SlotCenter(int width, int height, int slotIndex)
    {
        double angleRad = (-90.0 + slotIndex * (360.0 / SlotCount)) * Math.PI / 180.0;
        double radius = height * 0.252;
        int sx = (int)Math.Round(width * 0.5 + radius * Math.Cos(angleRad));
        int sy = (int)Math.Round(height * 0.5 + radius * Math.Sin(angleRad));
        return (sx, sy);
    }

    public ToolWheelResult Detect(Mat bgr, bool matchSlots = true)
    {
        if (bgr is null || bgr.Empty())
            return new ToolWheelResult();

        int hImg = bgr.Height;
        int wImg = bgr.Width;
        int patchHalf = Math.Max(12, (int)Math.Round(hImg * 0.028));

        int creamSlots = 0;
        int glyphSlots = 0;
        int selectedIdx = -1;
        int bestYellow = 0;

        using Mat hsv = new();
        using Mat creamMask = new();
        using Mat yellowMask = new();
        using Mat glyphMask = new();

        for (int slot = 0; slot < SlotCount; slot++)
        {
            var (sx, sy) = SlotCenter(wImg, hImg, slot);
            int x1 = Math.Clamp(sx - patchHalf, 0, wImg - 1);
            int y1 = Math.Clamp(sy - patchHalf, 0, hImg - 1);
            int x2 = Math.Min(wImg, x1 + patchHalf * 2);
            int y2 = Math.Min(hImg, y1 + patchHalf * 2);

            using Mat patch = new(bgr, new Rect(x1, y1, Math.Max(1, x2 - x1), Math.Max(1, y2 - y1)));
            double area = Math.Max(1, patch.Rows * patch.Cols);
            Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);

            Cv2.InRange(hsv, new Scalar(12, 8, 195), new Scalar(42, 75, 255), creamMask);
            Cv2.InRange(hsv, new Scalar(20, 120, 200), new Scalar(36, 255, 255), yellowMask);
            Cv2.InRange(hsv, new Scalar(6, 32, 15), new Scalar(46, 255, 153), glyphMask);

            double creamRatio = Cv2.CountNonZero(creamMask) / area;
            int yCount = Cv2.CountNonZero(yellowMask);
            double yRatio = yCount / area;
            double glyphRatio = Cv2.CountNonZero(glyphMask) / area;

            bool isSlotSurface = creamRatio >= 0.35 || yRatio >= 0.35;
            if (isSlotSurface)
            {
                creamSlots++;
                // Real tool-wheel buttons contain a dark-brown tool glyph inside the cream disc;
                // uniform sunlit snow / bright sand matches creamMask on 7-9 slots with ~0 glyph pixels.
                if (glyphRatio is >= 0.015 and <= 0.45)
                    glyphSlots++;
            }
            if (yRatio >= 0.35 && yCount > bestYellow)
            {
                bestYellow = yCount;
                selectedIdx = slot;
            }
        }

        if (creamSlots < 7 || (glyphSlots < 2 && selectedIdx < 0))
            return new ToolWheelResult(false, creamSlots, -1);

        if (!matchSlots)
            return new ToolWheelResult(true, creamSlots, selectedIdx);

        var slots = MatchAllSlots(bgr, selectedIdx);
        int knownTools = slots.Count(s => s.Tool != FishingToolType.Unknown && s.Tool != FishingToolType.Empty);
        if (knownTools < 2 && selectedIdx < 0)
            return new ToolWheelResult(false, creamSlots, -1, Array.Empty<WheelSlotMatch>());

        return new ToolWheelResult(true, creamSlots, selectedIdx, slots);
    }

    private WheelSlotMatch[] MatchAllSlots(Mat bgr, int selectedIdx)
    {
        int hImg = bgr.Height;
        int wImg = bgr.Width;
        int half = Math.Max(1, (int)Math.Round(hImg * 56.0 / 1080.0));
        var frameBounds = new FishingPixelRect(0, 0, wImg, hImg);
        var matches = new WheelSlotMatch[SlotCount];

        using Mat normPatch = new();
        using Mat hsv = new();
        using Mat glyph = new();
        using Mat faintGlyph = new();
        using Mat selGlyph = new();
        using Mat matchRes = new();

        for (int slot = 0; slot < SlotCount; slot++)
        {
            var (sx, sy) = SlotCenter(wImg, hImg, slot);
            var box = new FishingPixelRect(sx - half, sy - half, half * 2, half * 2).Intersect(frameBounds);
            using Mat patch = box.CropView(bgr);
            Cv2.Resize(patch, normPatch, WheelSearchSize, 0, 0, InterpolationFlags.Linear);
            Cv2.CvtColor(normPatch, hsv, ColorConversionCodes.BGR2HSV);

            Cv2.InRange(hsv, new Scalar(6, 32, 15), new Scalar(46, 255, 153), glyph);
            Cv2.InRange(hsv, new Scalar(6, 8, 15), new Scalar(55, 135, 224), faintGlyph);
            bool isSel = selectedIdx == slot;
            if (isSel)
                Cv2.InRange(hsv, new Scalar(6, 8, 15), new Scalar(55, 255, 205), selGlyph);

            FishingToolType bestTool = FishingToolType.Unknown;
            double bestScore = 0.0;
            double secondScore = 0.0;

            foreach (var (groupTool, entries) in _slotGroups)
            {
                double groupScore = 0.0;
                foreach (var (maskGray, selectedOnly) in entries)
                {
                    if (selectedOnly && !isSel) continue;
                    Mat signal = selectedOnly && isSel
                        ? selGlyph
                        : (groupTool is FishingToolType.Hands or FishingToolType.Empty ? faintGlyph : glyph);

                    if (signal.Width < maskGray.Width || signal.Height < maskGray.Height)
                        continue;

                    Cv2.MatchTemplate(signal, maskGray, matchRes, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(matchRes, out _, out double mval);
                    if (mval > groupScore)
                        groupScore = mval;
                }

                if (groupScore > bestScore)
                {
                    secondScore = bestScore;
                    bestScore = groupScore;
                    bestTool = groupTool;
                }
                else if (groupScore > secondScore)
                {
                    secondScore = groupScore;
                }
            }

            if (bestScore < 0.58 || (bestScore - secondScore) < 0.12)
                bestTool = FishingToolType.Unknown;

            matches[slot] = new WheelSlotMatch(
                slot,
                new FishingPoint2f(sx, sy),
                bestTool,
                bestScore,
                new FishingPoint2f(sx / (float)wImg, sy / (float)hImg));
        }

        return matches;
    }

    public void Dispose()
    {
        foreach (var (_, entries) in _slotGroups)
            foreach (var (mat, _) in entries)
                mat.Dispose();
    }
}
