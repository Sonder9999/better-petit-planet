using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

internal static class CurrentToolDetector
{
    private static readonly AnchoredRect Tab = At1080p(1798, 898, 1856, 925, AnchorMode.BottomRight);
    private static readonly AnchoredRect Icon = At1080p(1790, 815, 1868, 898, AnchorMode.BottomRight);
    private static readonly AnchoredRect Action = At1080p(1693, 969, 1768, 1036, AnchorMode.BottomRight);
    private static readonly AnchoredRect HiddenTabAction = At1080p(1797, 969, 1872, 1036, AnchorMode.BottomRight);
    private static readonly AnchoredRect Fallback = At1080p(1680, 910, 1895, 1065, AnchorMode.BottomRight);
    private static readonly GameTool[] KnownTools = Enum.GetValues<GameTool>().Where(tool => tool != GameTool.Unknown).ToArray();

    public static Signal<CurrentToolObservation> Detect(DetectorFrame frame, bool promptOnly = false)
    {
        var thresholds = frame.Thresholds;
        if (frame.Profile.Templates is not { } templates)
            return Signal<CurrentToolObservation>.Unavailable;
        var badge = templates.Get("tools/TabKey");
        using var tab = ReadGray(frame, Tab);
        if (badge is null || tab is null)
            return Signal<CurrentToolObservation>.Unavailable;

        bool tabVisible = Match(tab, badge) >= thresholds.Number("tool.tabMatch", 0.82);
        using var action = ReadGray(frame, tabVisible ? Action : HiddenTabAction);
        if (action is null)
            return Signal<CurrentToolObservation>.Unavailable;
        double actionThreshold = thresholds.Number("tool.actionMatch", 0.75);
        var fishingTemplate = templates.Get("tools/FishingRod.action");
        bool fishingAction = Match(action, fishingTemplate) >= actionThreshold;
        if (promptOnly && !tabVisible)
            return fishingTemplate is null ? Signal<CurrentToolObservation>.Unavailable :
                Signal<CurrentToolObservation>.Available(new(GameTool.Unknown, 0, false, fishingAction));

        var available = KnownTools.Select(tool => new ToolTemplates(tool, templates.Get($"tools/{tool}"),
            templates.Get($"tools/{tool}.action"))).Where(tool => tool.Icon is not null || tool.Action is not null).ToArray();
        if (available.Length == 0)
            return Signal<CurrentToolObservation>.Unavailable;
        if (!tabVisible)
            return DetectWithoutTab(frame, available, fishingAction);

        using var icon = ReadGray(frame, Icon);
        if (icon is null)
            return Signal<CurrentToolObservation>.Unavailable;

        var ranked = available.Select(tool => (Templates: tool, Score: Match(icon, tool.Icon)))
            .OrderByDescending(match => match.Score).ToArray();
        var (winner, best) = ranked[0];
        double second = ranked.Length > 1 ? ranked[1].Score : 0;
        bool recognized = best >= thresholds.Number("tool.iconMatch", 0.72) &&
            best - second >= thresholds.Number("tool.iconMargin", 0.12) &&
            (best >= thresholds.Number("tool.iconStrongMatch", 0.85) ||
             winner.Action is not null && Match(action, winner.Action) >= actionThreshold);
        return Signal<CurrentToolObservation>.Available(new(recognized ? winner.Tool : GameTool.Unknown, best, true,
            recognized && winner.Tool == GameTool.FishingRod && fishingAction));
    }

    private static Signal<CurrentToolObservation> DetectWithoutTab(DetectorFrame frame, ToolTemplates[] tools, bool fishingAction)
    {
        using var patch = ReadGray(frame, Fallback);
        if (patch is null)
            return Signal<CurrentToolObservation>.Unavailable;

        double rod = 0;
        double other = 0;
        var otherTool = GameTool.Unknown;
        foreach (var tool in tools)
        {
            double score = Math.Max(Match(patch, tool.Icon), Match(patch, tool.Action));
            if (tool.Tool == GameTool.FishingRod)
                rod = score;
            else if (score > other)
                (otherTool, other) = (tool.Tool, score);
        }

        var thresholds = frame.Thresholds;
        double margin = thresholds.Number("tool.hiddenTabMargin", 0.06);
        // A hidden slot over water can match another icon despite a positive fishing prompt.
        if (!fishingAction && other >= thresholds.Number("tool.hiddenTabOther", 0.70) && other - rod >= margin)
            return Signal<CurrentToolObservation>.Available(new(otherTool, other, false, false));
        if (rod >= thresholds.Number("tool.hiddenTabRod", 0.65) && rod - other >= margin)
            return Signal<CurrentToolObservation>.Available(new(GameTool.FishingRod, rod, false, fishingAction));
        return Signal<CurrentToolObservation>.Available(new(GameTool.Unknown, Math.Max(rod, other), false, false));
    }

    private static Mat? ReadGray(DetectorFrame frame, AnchoredRect roi)
    {
        var sample = frame.Read(roi, new PixelSize((int)Math.Round(roi.Width * 1920), (int)Math.Round(roi.Height * 1080)));
        return sample is null ? null : Convert(sample, ColorConversionCodes.BGRA2GRAY);
    }

    private sealed record ToolTemplates(GameTool Tool, GrayTemplate? Icon, GrayTemplate? Action);
}
