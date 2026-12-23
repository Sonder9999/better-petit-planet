using System.Collections.Immutable;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

internal static class ToolWheelDetector
{
    internal const int SlotCount = 9;
    private static readonly GameTool[] KnownTools = Enum.GetValues<GameTool>().Where(tool => tool != GameTool.Unknown).ToArray();

    public static Signal<ToolWheelObservation> Detect(DetectorFrame frame)
    {
        var client = frame.ClientSize;
        var center = new ClientPoint(0.5, 0.5);
        int half = Math.Max(1, (int)Math.Round(frame.LengthScale * 56));
        var bounds = new PixelRect(0, 0, client.Width, client.Height);
        var thresholds = frame.Thresholds;
        var patches = new Capture.CaptureFrame[SlotCount];
        int creamSlots = 0;
        int glyphSlots = 0;
        int? selected = null;
        double bestYellow = 0;
        double gate = thresholds.Number("wheel.slotFill", 0.35);
        double glyphMin = thresholds.Number("wheel.glyphMinRatio", 0.015, 0, 1);
        double glyphMax = thresholds.Number("wheel.glyphMaxRatio", 0.45, 0, 1);
        int minGlyphSlots = (int)Math.Round(thresholds.Number("wheel.minimumGlyphSlots", 2, 0, SlotCount));
        double minimumSlots = thresholds.Number("wheel.minimumSlots", 7, 1, SlotCount);
        using var cream = new Mat();
        using var yellow = new Mat();
        using var glyph = new Mat();

        for (int slot = 0; slot < SlotCount; slot++)
        {
            var (x, y) = SlotCenter(client, slot, thresholds);
            var rect = PixelRect.Intersect(bounds, new PixelRect(x - half, y - half, half * 2, half * 2));
            if (rect.Width != half * 2 || rect.Height != half * 2 ||
                frame.Read(rect, new PixelSize(56, 56)) is not { } patch)
            {
                return Signal<ToolWheelObservation>.Unavailable;
            }

            patches[slot] = patch;
            using var hsv = HSV(patch);
            using var interior = new Mat(hsv, new Rect(13, 13, 30, 30));
            Mask(interior, cream, thresholds, "wheel.cream", new(12, 8, 195), new(42, 75, 255));
            Mask(interior, yellow, thresholds, "wheel.yellow", new(20, 120, 200), new(36, 255, 255));
            Mask(interior, glyph, thresholds, "wheel.glyph", new(6, 32, 15), new(46, 255, 153));
            double yellowRatio = Ratio(yellow);
            if (Ratio(cream) >= gate || yellowRatio >= gate)
            {
                creamSlots++;
                // Real tool-wheel buttons contain a dark-brown tool glyph inside the cream disc;
                // uniform sunlit snow or bright sand matches cream on 7-9 slots with near-zero glyph ink.
                double glyphRatio = Ratio(glyph);
                if (glyphRatio >= glyphMin && glyphRatio <= glyphMax)
                    glyphSlots++;
            }
            if (yellowRatio >= gate && yellowRatio > bestYellow)
                (selected, bestYellow) = (slot, yellowRatio);
            // Even if every remaining slot matches, the wheel cannot pass the gate.
            if (creamSlots + SlotCount - slot - 1 < minimumSlots)
                return Signal<ToolWheelObservation>.Available(new(ToolWheelState.Closed, null, center, []));
        }

        if (glyphSlots < minGlyphSlots && !selected.HasValue)
        {
            return Signal<ToolWheelObservation>.Available(new(ToolWheelState.Closed, null, center, []));
        }

        var matches = ImmutableArray.CreateBuilder<WheelSlotMatch>(SlotCount);
        for (int slot = 0; slot < SlotCount; slot++)
        {
            var (x, y) = SlotCenter(client, slot, thresholds);
            var (tool, score) = MatchSlot(patches[slot], frame.Profile, slot == selected);
            matches.Add(new(slot, tool, score, ToClientPoint(x, y, client)));
        }
        int knownTools = matches.Count(slot => slot.Tool is not (GameTool.Unknown or GameTool.Empty));
        var state = selected.HasValue || knownTools >= 2
            ? ToolWheelState.Open : ToolWheelState.Unknown;
        return Signal<ToolWheelObservation>.Available(new(state, selected, center, matches.MoveToImmutable()));
    }

    private static (int X, int Y) SlotCenter(PixelSize client, int index, VisionThresholds thresholds)
    {
        double angle = (-90 + index * (360.0 / SlotCount)) * Math.PI / 180;
        double radius = client.Height * thresholds.Number("wheel.radiusByHeight", 0.252, 0.1, 0.4);
        return ((int)Math.Round(client.Width * 0.5 + radius * Math.Cos(angle)),
            (int)Math.Round(client.Height * 0.5 + radius * Math.Sin(angle)));
    }

    private static (GameTool Tool, double Score) MatchSlot(Capture.CaptureFrame sample, PerceptionProfile profile, bool selected)
    {
        using var hsv = HSV(sample);
        using var glyph = new Mat();
        using var faint = new Mat();
        using var selectedGlyph = new Mat();
        var thresholds = profile.Thresholds;
        Mask(hsv, glyph, thresholds, "wheel.glyph", new(6, 32, 15), new(46, 255, 153));
        Mask(hsv, faint, thresholds, "wheel.faintGlyph", new(6, 8, 15), new(55, 135, 224));
        if (selected)
            Mask(hsv, selectedGlyph, thresholds, "wheel.selectedGlyph", new(6, 8, 15), new(55, 255, 205));

        GameTool winner = GameTool.Unknown;
        double best = 0;
        double second = 0;
        foreach (var tool in KnownTools)
        {
            Mat signal = tool is GameTool.Hands or GameTool.Empty ? faint : glyph;
            double score = Match(signal, profile.Templates?.Get($"tool_wheel/{tool}"));
            if (selected)
                score = Math.Max(score, Match(selectedGlyph, profile.Templates?.Get($"tool_wheel/{tool}.selected")));

            if (score > best)
                (winner, best, second) = (tool, score, best);
            else if (score > second)
                second = score;
        }

        if (best < thresholds.Number("wheel.slotMatch", 0.58) || best - second < thresholds.Number("wheel.slotMargin", 0.12))
            winner = GameTool.Unknown;
        return (winner, best);
    }

}
