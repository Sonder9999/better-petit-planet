using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.GameTask.Music.Model;

namespace BetterPetitPlanet.GameTask.Music.Service;

/// <summary>
/// 简谱文本 / 图片导出与导入（半拍粒度 + 连着/分开 + 连奏组 + 小节/拍数提示）。
/// 约定格式（以“半拍”为最小网格单位，默认 8 拍 = 16 半拍一行）：
///   1~7        = do~ti，映射到 lane A/S/D/F/J/K/L（游戏 7 个白键，无八度）
///   (1 2 3) / [连 1 2 3] = 连奏组（连续紧邻的音符自动识别为连奏，表示“连着奏”）
///   - / ~      = 延长/连着前一音符（每个符号代表 0.5 拍，Hold 持续）
///   0 / .      = 休止/断开（每个符号代表 0.5 拍，表示“分开 / 停顿”）
///   |          = 小节线（按拍号折算半拍数划分，不影响时间）
///   空行       = 段落/乐句断开（导入时自动忽略空行）
///   #          = 注释行；# Title: / # Artist: / # BPM: / # TimeSignature: / # Instrument: / # Key: / # Version: 用于元数据
/// </summary>
public static class SimpleScoreService
{
    private const int HalfBeatsPerBeat = 2;

    private static readonly string[] DegreeToLane = ["", "A", "S", "D", "F", "J", "K", "L"];

    private static readonly Dictionary<string, int> LaneToDegree = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = 1,
        ["S"] = 2,
        ["D"] = 3,
        ["F"] = 4,
        ["J"] = 5,
        ["K"] = 6,
        ["L"] = 7,
    };

    public sealed class ParseResult
    {
        public List<PerformanceEvent> Events { get; } = [];
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public double? Bpm { get; set; }
        public string? TimeSignature { get; set; }
        public string? Instrument { get; set; }
        public string? Key { get; set; }
        public string? Version { get; set; }
    }

    private sealed record SlotItem(string Token, bool IsLegatoMember);

    // ============================================================
    // 导出 TXT（默认 8 拍 = 16 半拍一行，带行首小节号与拍数注释提示）
    // ============================================================

    public static string ExportToText(
        PerformanceTimeline timeline,
        double bpm,
        string timeSignature,
        int beatsPerLine = 8)
    {
        beatsPerLine = Math.Clamp(beatsPerLine, 1, 64);
        int halfBeatsPerLine = beatsPerLine * HalfBeatsPerBeat;

        var meta = timeline?.Metadata;
        var sb = new StringBuilder();
        WriteMetadataHeader(sb, meta, bpm, timeSignature, beatsPerLine);
        sb.AppendLine();

        if (timeline?.Events == null || timeline.Events.Count == 0)
        {
            sb.AppendLine("# 空曲谱");
            return sb.ToString();
        }

        double beatMs = 60000.0 / Math.Clamp(bpm, 30.0, 400.0);
        double halfBeatMs = beatMs / HalfBeatsPerBeat;
        int beatsPerBar = Math.Max(1, ParseBeatsPerBar(timeSignature));
        int halfBeatsPerBar = beatsPerBar * HalfBeatsPerBeat;

        var notes = timeline.Events.OrderBy(e => e.TimeMs).ToList();
        var slots = BuildHalfBeatSlots(notes, halfBeatMs);

        var lines = new List<List<SlotItem>>();
        var currentLine = new List<SlotItem>();
        foreach (var slot in slots)
        {
            currentLine.Add(slot);
            if (currentLine.Count == halfBeatsPerLine)
            {
                lines.Add(currentLine);
                currentLine = new List<SlotItem>();
            }
        }
        if (currentLine.Count > 0)
        {
            lines.Add(currentLine);
        }

        for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            var lineSlots = lines[lineIdx];
            int lineStartSlot = lineIdx * halfBeatsPerLine;
            int startBar = (lineStartSlot / halfBeatsPerBar) + 1;
            int startBeat = (lineStartSlot / HalfBeatsPerBeat) + 1;
            int endBeat = ((lineStartSlot + lineSlots.Count - 1) / HalfBeatsPerBeat) + 1;

            sb.AppendLine($"# #{startBar} | {startBeat}-{endBeat}拍");

            int i = 0;
            while (i < lineSlots.Count)
            {
                if (IsConnectedSlot(lineSlots, i))
                {
                    int start = i;
                    var connectedTokens = new List<string>();
                    while (i < lineSlots.Count && IsConnectedSlot(lineSlots, i))
                    {
                        connectedTokens.Add(lineSlots[i].Token);
                        i++;
                    }

                    if (connectedTokens.Count >= 2)
                    {
                        sb.Append("[连 ");
                        sb.Append(string.Join(' ', connectedTokens));
                        sb.Append("] ");
                    }
                    else
                    {
                        sb.Append(connectedTokens[0]);
                        sb.Append(" / ");
                    }

                    for (int idx = start; idx < i; idx++)
                    {
                        AppendBarBoundaryInLine(sb, lineStartSlot + idx, halfBeatsPerBar);
                    }
                }
                else
                {
                    sb.Append(lineSlots[i].Token);
                    sb.Append(" / ");
                    AppendBarBoundaryInLine(sb, lineStartSlot + i, halfBeatsPerBar);
                    i++;
                }
            }

            sb.AppendLine();

            if (lineSlots[^1].Token is "0" or ".")
            {
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static void AppendBarBoundaryInLine(
        StringBuilder sb,
        int absoluteSlotIndex,
        int halfBeatsPerBar)
    {
        if ((absoluteSlotIndex + 1) % halfBeatsPerBar == 0)
        {
            sb.Append("| ");
        }
    }

    private static void WriteMetadataHeader(
        StringBuilder sb,
        PetitSongMetadata? meta,
        double bpm,
        string timeSignature,
        int beatsPerLine)
    {
        sb.AppendLine($"# 简谱文本格式 v3（半拍粒度，每行 {beatsPerLine} 拍 / {beatsPerLine * HalfBeatsPerBeat} 半拍；1~7=音阶；[连 ...]=连奏；-=延音；0=断开；|=小节线）");
        sb.AppendLine($"# Title: {meta?.Title ?? "未命名曲谱"}");
        sb.AppendLine($"# Artist: {meta?.Artist ?? "Unknown"}");
        sb.AppendLine($"# BPM: {bpm.ToString("0.##", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"# TimeSignature: {timeSignature}");
        sb.AppendLine($"# Instrument: {meta?.Instrument ?? "Recorder"}");
        sb.AppendLine($"# Key: {meta?.Key ?? "C"}");
        sb.AppendLine($"# Version: {meta?.Version ?? "1.0.0"}");
    }

    // ============================================================
    // 导出 PNG（暖纸卡片排版 + 拍组节奏 + 连音弧线 + 延音下划线 + 冻结笔刷）
    // ============================================================

    public static void ExportToImage(
        PerformanceTimeline timeline,
        double bpm,
        string timeSignature,
        string filePath,
        int beatsPerLine = 8)
    {
        beatsPerLine = Math.Clamp(beatsPerLine, 1, 64);
        int halfBeatsPerLine = beatsPerLine * HalfBeatsPerBeat;

        double beatMs = 60000.0 / Math.Clamp(bpm, 30.0, 400.0);
        double halfBeatMs = beatMs / HalfBeatsPerBeat;
        int beatsPerBar = Math.Max(1, ParseBeatsPerBar(timeSignature));
        int halfBeatsPerBar = beatsPerBar * HalfBeatsPerBeat;

        var notes = timeline?.Events?.OrderBy(e => e.TimeMs).ToList() ?? [];
        var slots = BuildHalfBeatSlots(notes, halfBeatMs);
        int totalActualHalfBeats = slots.Count;

        var lines = new List<List<SlotItem>>();
        var current = new List<SlotItem>();
        foreach (var s in slots)
        {
            current.Add(s);
            if (current.Count == halfBeatsPerLine)
            {
                lines.Add(current);
                current = new List<SlotItem>();
            }
        }
        if (current.Count > 0)
        {
            while (current.Count < halfBeatsPerLine) current.Add(new SlotItem("0", false));
            lines.Add(current);
        }
        if (lines.Count == 0)
        {
            lines.Add(Enumerable.Repeat(new SlotItem("0", false), halfBeatsPerLine).ToList());
        }

        const double dpi = 96.0;
        const double marginX = 48.0;
        const double marginTop = 38.0;
        const double marginBottom = 34.0;

        const double titleFontSize = 26.0;
        const double metaFontSize = 13.5;
        const double legendFontSize = 12.0;

        const double leftGutterWidth = 76.0;
        const double slotFontSize = 22.0;
        const double slotWidth = 30.0;
        const double beatGap = 10.0;
        const double barGap = 24.0;

        const double rulerHeight = 20.0;
        const double noteRowHeight = 54.0;
        const double lineSpacing = 22.0;
        double singleLineTotalHeight = rulerHeight + noteRowHeight + lineSpacing;

        int barsPerLine = Math.Max(1, (halfBeatsPerLine + halfBeatsPerBar - 1) / halfBeatsPerBar);
        int totalBeatGapsPerLine = Math.Max(0, halfBeatsPerLine / HalfBeatsPerBeat - 1);
        double gridWidth = halfBeatsPerLine * slotWidth
                         + totalBeatGapsPerLine * beatGap
                         + barGap * Math.Max(0, barsPerLine - 1);

        double width = Math.Max(1020.0, marginX * 2 + leftGutterWidth + gridWidth + 16.0);

        double titleY = marginTop;
        double metaY = titleY + titleFontSize * 1.45;
        double headerDividerY = metaY + metaFontSize * 1.9;
        double gridTop = headerDividerY + 18.0;
        double legendY = gridTop + lines.Count * singleLineTotalHeight + 8.0;
        double height = legendY + legendFontSize * 1.8 + marginBottom;

        SolidColorBrush MakeBrush(byte r, byte g, byte b, byte a = 255)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        Pen MakePen(Brush brush, double thickness, DashStyle? dash = null)
        {
            var pen = new Pen(brush, thickness);
            if (dash != null) pen.DashStyle = dash;
            pen.Freeze();
            return pen;
        }

        var bgBrush = MakeBrush(250, 248, 243);
        var cardBrush = MakeBrush(255, 255, 253);
        var borderBrush = MakeBrush(226, 221, 210);
        var titleBrush = MakeBrush(24, 24, 27);
        var metaBrush = MakeBrush(92, 92, 100);
        var barNoBrush = MakeBrush(166, 48, 36);
        var beatRangeBrush = MakeBrush(120, 116, 108);
        var beatNumBrush = MakeBrush(82, 76, 68);
        var halfDotBrush = MakeBrush(185, 180, 170);

        var noteBrush = MakeBrush(24, 24, 27);
        var legatoBrush = MakeBrush(18, 122, 74);
        var legatoBgBrush = MakeBrush(220, 244, 232, 170);
        var holdBrush = MakeBrush(29, 92, 168);
        var holdBgBrush = MakeBrush(224, 236, 252, 150);
        var restBrush = MakeBrush(168, 165, 158);
        var barLineBrush = MakeBrush(176, 56, 42, 210);

        var cardBorderPen = MakePen(borderBrush, 1.0);
        var beatDividerPen = MakePen(MakeBrush(235, 231, 222), 1.0, DashStyles.Dot);
        var barLinePen = MakePen(barLineBrush, 1.8);
        var finalBarPen = MakePen(barLineBrush, 2.4);
        var legatoArcPen = MakePen(legatoBrush, 2.0);
        var holdUnderlinePen = MakePen(holdBrush, 2.4);

        var titleTypeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var uiTypeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var uiBoldTypeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var noteTypeface = new Typeface(new FontFamily("Consolas, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var rulerTypeface = new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        double gridLeft = marginX + leftGutterWidth;

        double GetSlotX(int slotIndex)
        {
            int completedBars = slotIndex / halfBeatsPerBar;
            int completedBeats = slotIndex / HalfBeatsPerBeat;
            int extraBeatGaps = Math.Max(0, completedBeats - completedBars * beatsPerBar);
            return gridLeft
                   + slotIndex * slotWidth
                   + extraBeatGaps * beatGap
                   + completedBars * barGap;
        }

        FormattedText CreateFt(string text, Typeface tf, double size, Brush brush) =>
            new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, size, brush, dpi);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, width, height));
            dc.DrawRoundedRectangle(
                cardBrush,
                cardBorderPen,
                new Rect(marginX - 14, headerDividerY + 8, gridWidth + leftGutterWidth + 28, lines.Count * singleLineTotalHeight + 10),
                10, 10);

            var title = timeline?.Metadata?.Title;
            var titleFt = CreateFt(
                string.IsNullOrWhiteSpace(title) ? "未命名简谱" : title,
                titleTypeface, titleFontSize, titleBrush);
            dc.DrawText(titleFt, new Point(marginX, titleY));

            var meta = timeline?.Metadata;
            double totalBeats = totalActualHalfBeats / (double)HalfBeatsPerBeat;
            string metaText =
                $"调性: {meta?.Key ?? "C"}   ·   " +
                $"拍号: {timeSignature}   ·   " +
                $"速度: {bpm.ToString("0.##", CultureInfo.InvariantCulture)} BPM   ·   " +
                $"乐器: {meta?.Instrument ?? "Recorder"}   ·   " +
                $"每行: {beatsPerLine}拍   ·   " +
                $"总长: {totalBeats.ToString("0.#", CultureInfo.InvariantCulture)}拍   ·   " +
                $"作者: {meta?.Artist ?? "Unknown"}";
            var metaFt = CreateFt(metaText, uiTypeface, metaFontSize, metaBrush);
            dc.DrawText(metaFt, new Point(marginX, metaY));

            for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
            {
                var line = lines[lineIdx];
                double lineTop = gridTop + lineIdx * singleLineTotalHeight;
                double rulerTop = lineTop + 2;
                double noteTop = lineTop + rulerHeight + 4;
                double noteBottom = noteTop + noteRowHeight - 6;
                double noteCenterY = (noteTop + noteBottom) * 0.5;

                int lineStartSlot = lineIdx * halfBeatsPerLine;
                int startBar = (lineStartSlot / halfBeatsPerBar) + 1;
                int startBeat = (lineStartSlot / HalfBeatsPerBeat) + 1;
                int endBeat = ((lineStartSlot + halfBeatsPerLine - 1) / HalfBeatsPerBeat) + 1;

                var barFt = CreateFt($"第{startBar}小节", uiBoldTypeface, 12.5, barNoBrush);
                dc.DrawText(barFt, new Point(marginX - 4, noteTop + 4));

                var beatRangeFt = CreateFt($"{startBeat}–{endBeat}拍", uiTypeface, 11.5, beatRangeBrush);
                dc.DrawText(beatRangeFt, new Point(marginX - 4, noteTop + 24));

                for (int b = 0; b < beatsPerLine; b++)
                {
                    int firstHalfIdx = b * HalfBeatsPerBeat;
                    if (firstHalfIdx + 1 < line.Count)
                    {
                        double midX = GetSlotX(firstHalfIdx) + slotWidth + 1.0;
                        dc.DrawLine(beatDividerPen, new Point(midX, noteTop + 8), new Point(midX, noteBottom - 6));
                    }
                }

                int segIdx = 0;
                while (segIdx < line.Count)
                {
                    if (IsConnectedSlot(line, segIdx))
                    {
                        int start = segIdx;
                        while (segIdx < line.Count && IsConnectedSlot(line, segIdx))
                        {
                            segIdx++;
                        }
                        double x1 = GetSlotX(start) - 3;
                        double x2 = GetSlotX(segIdx - 1) + slotWidth + 3;
                        bool isHoldOnly = Enumerable.Range(start, segIdx - start)
                            .All(k => line[k].Token is "-" or "~" or "—");
                        var bg = isHoldOnly ? holdBgBrush : legatoBgBrush;
                        dc.DrawRoundedRectangle(bg, null, new Rect(x1, noteTop + 3, Math.Max(6, x2 - x1), noteBottom - noteTop - 6), 6, 6);
                    }
                    else
                    {
                        segIdx++;
                    }
                }

                for (int i = 0; i < line.Count; i++)
                {
                    double slotX = GetSlotX(i);
                    double slotCenterX = slotX + slotWidth * 0.5;
                    bool isBeatStart = i % HalfBeatsPerBeat == 0;

                    if (isBeatStart)
                    {
                        int beatInBar = ((i % halfBeatsPerBar) / HalfBeatsPerBeat) + 1;
                        var beatFt = CreateFt(beatInBar.ToString(CultureInfo.InvariantCulture), rulerTypeface, 12.0, beatNumBrush);
                        dc.DrawText(beatFt, new Point(slotCenterX - beatFt.Width * 0.5, rulerTop));
                    }
                    else
                    {
                        dc.DrawEllipse(halfDotBrush, null, new Point(slotCenterX, rulerTop + 8), 1.8, 1.8);
                    }

                    var token = line[i].Token;
                    bool isHold = token is "-" or "~" or "—";
                    bool isRest = token is "0" or ".";
                    bool connected = IsConnectedSlot(line, i);

                    string displayToken = isHold ? "—" : isRest ? "·" : token;
                    Brush tokenBrush = isHold ? holdBrush
                                     : isRest ? restBrush
                                     : connected ? legatoBrush
                                     : noteBrush;

                    double currentFontSize = isRest ? 24.0 : slotFontSize;
                    var tokenFt = CreateFt(displayToken, noteTypeface, currentFontSize, tokenBrush);
                    double drawX = slotCenterX - tokenFt.Width * 0.5;
                    double drawY = noteCenterY - tokenFt.Height * 0.5 + (isRest ? -2.0 : 0.0);
                    dc.DrawText(tokenFt, new Point(drawX, drawY));

                    if (isHold && i > 0 && line[i - 1].Token is not ("0" or "."))
                    {
                        double prevCenterX = GetSlotX(i - 1) + slotWidth * 0.5;
                        double lineY = drawY + tokenFt.Height + 2.0;
                        dc.DrawLine(holdUnderlinePen, new Point(prevCenterX, lineY), new Point(slotCenterX, lineY));
                    }

                    if (connected && !isHold && IsDegreeToken(token) && i > 0 && IsConnectedSlot(line, i - 1))
                    {
                        double prevCenterX = GetSlotX(i - 1) + slotWidth * 0.5;
                        double arcY = Math.Max(noteTop + 5.0, drawY - 3.0);
                        double midX = (prevCenterX + slotCenterX) * 0.5;
                        double ctrlY = Math.Max(noteTop + 1.0, arcY - 6.0);

                        var geo = new StreamGeometry();
                        using (var ctx = geo.Open())
                        {
                            ctx.BeginFigure(new Point(prevCenterX + 2, arcY), false, false);
                            ctx.QuadraticBezierTo(new Point(midX, ctrlY), new Point(slotCenterX - 2, arcY), true, false);
                        }
                        geo.Freeze();
                        dc.DrawGeometry(null, legatoArcPen, geo);
                    }
                }

                for (int b = 1; b <= barsPerLine; b++)
                {
                    int endSlotIndex = Math.Min(line.Count, b * halfBeatsPerBar);
                    double barX = GetSlotX(endSlotIndex - 1) + slotWidth + barGap * 0.5;
                    bool isVeryEnd = lineIdx == lines.Count - 1 && b == barsPerLine;

                    dc.DrawLine(barLinePen, new Point(barX, noteTop + 2), new Point(barX, noteBottom - 2));
                    if (isVeryEnd)
                    {
                        dc.DrawLine(finalBarPen, new Point(barX + 4.5, noteTop + 2), new Point(barX + 4.5, noteBottom - 2));
                    }
                }
            }

            var legendFt = CreateFt(
                "图例：1–7 音阶（A/S/D/F/J/K/L）  ·  绿底弧线 = 连奏  ·  蓝线 — = 延音  ·  · = 半拍休止  ·  竖线 = 小节划分",
                uiTypeface, legendFontSize, metaBrush);
            dc.DrawText(legendFt, new Point(marginX, legendY));
        }

        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(width)),
            Math.Max(1, (int)Math.Ceiling(height)),
            dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    // ============================================================
    // 导入 TXT（兼容 [连 ...]、(1 2 3)、- 延音、0 断开、/ 分隔、| 小节线）
    // ============================================================

    public static ParseResult ImportFromText(string text, double fallbackBpm, string fallbackTimeSignature)
    {
        var result = new ParseResult();
        if (string.IsNullOrWhiteSpace(text)) return result;

        double bpm = fallbackBpm;
        string timeSig = fallbackTimeSignature;
        var contentLines = new List<string>();

        foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.None))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                var meta = trimmed.TrimStart('#').Trim();
                if (TryReadMeta(meta, "BPM", out var val) &&
                    double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedBpm))
                {
                    bpm = parsedBpm;
                    result.Bpm = bpm;
                }
                else if (TryReadMeta(meta, "TimeSignature", out var ts) ||
                         TryReadMeta(meta, "拍号", out ts) ||
                         TryReadMeta(meta, "Time", out ts))
                {
                    if (!string.IsNullOrWhiteSpace(ts))
                    {
                        timeSig = ts;
                        result.TimeSignature = ts;
                    }
                }
                else if (TryReadMeta(meta, "Title", out var title) ||
                         TryReadMeta(meta, "曲名", out title))
                {
                    result.Title = title;
                }
                else if (TryReadMeta(meta, "Artist", out var artist) ||
                         TryReadMeta(meta, "作者", out artist))
                {
                    result.Artist = artist;
                }
                else if (TryReadMeta(meta, "Instrument", out var inst) ||
                         TryReadMeta(meta, "乐器", out inst))
                {
                    result.Instrument = inst;
                }
                else if (TryReadMeta(meta, "Key", out var key) ||
                         TryReadMeta(meta, "调性", out key))
                {
                    result.Key = key;
                }
                else if (TryReadMeta(meta, "Version", out var ver) ||
                         TryReadMeta(meta, "版本", out ver))
                {
                    result.Version = ver;
                }

                continue;
            }

            int hash = trimmed.IndexOf('#');
            if (hash >= 0) trimmed = trimmed.Substring(0, hash).Trim();
            if (trimmed.Length > 0) contentLines.Add(trimmed);
        }

        result.Bpm ??= bpm;
        result.TimeSignature ??= timeSig;

        double beatMs = 60000.0 / Math.Clamp(bpm, 30.0, 400.0);
        double halfBeatMs = beatMs / HalfBeatsPerBeat;
        int defaultHalfBeatTapMs = Math.Max(45, (int)Math.Round(halfBeatMs * 0.85));

        var tokens = TokenizeWithLegatoGroups(contentLines);

        int cursorHalfBeat = 0;
        PerformanceEvent? lastEvent = null;

        foreach (var (token, inLegatoGroup) in tokens)
        {
            if (token.Length == 0) continue;
            char first = token[0];

            if (first is '-' or '—' or '－' or '~')
            {
                if (lastEvent != null)
                {
                    int addMs = (int)Math.Round(halfBeatMs);
                    lastEvent.DurationMs = Math.Max(lastEvent.DurationMs, defaultHalfBeatTapMs) + addMs;
                    lastEvent.Kind = MusicNoteKind.Hold;
                }
                cursorHalfBeat++;
                continue;
            }

            if (first is '0' or '.' or '_' or '休')
            {
                lastEvent = null;
                cursorHalfBeat++;
                continue;
            }

            if (first is >= '1' and <= '7')
            {
                int degree = first - '0';
                int startMs = (int)Math.Round(cursorHalfBeat * halfBeatMs);

                if (inLegatoGroup && lastEvent != null && lastEvent.Kind == MusicNoteKind.Tap)
                {
                    int gapToNext = startMs - lastEvent.TimeMs;
                    if (gapToNext > lastEvent.DurationMs && gapToNext <= (int)Math.Round(beatMs * 2))
                    {
                        lastEvent.DurationMs = gapToNext;
                    }
                }

                var ev = new PerformanceEvent
                {
                    NoteId = Guid.NewGuid().ToString("N")[..8],
                    TimeMs = startMs,
                    Key = DegreeToLane[degree],
                    DurationMs = defaultHalfBeatTapMs,
                    Kind = MusicNoteKind.Tap,
                    Chord = degree.ToString(CultureInfo.InvariantCulture),
                    Lyric = token.Length > 1 ? token[1..].Trim() : null,
                };
                result.Events.Add(ev);
                lastEvent = ev;
                cursorHalfBeat++;
            }
        }

        return result;
    }

    private static List<(string Token, bool InLegatoGroup)> TokenizeWithLegatoGroups(List<string> contentLines)
    {
        var output = new List<(string Token, bool InLegatoGroup)>();

        foreach (var line in contentLines)
        {
            var expanded = line
                .Replace("[连", " ( ")
                .Replace("]", " ) ")
                .Replace("/", " ")
                .Replace("(", " ( ")
                .Replace(")", " ) ");

            var parts = expanded.Split(new[] { ' ', '\t', '|' }, StringSplitOptions.RemoveEmptyEntries);

            bool inGroup = false;
            foreach (var part in parts)
            {
                if (part == "(")
                {
                    inGroup = true;
                    continue;
                }
                if (part == ")")
                {
                    inGroup = false;
                    continue;
                }
                output.Add((part, inGroup));
            }
        }

        return output;
    }

    // ============================================================
    // 内部工具（半拍槽位 + 连奏组自动识别）
    // ============================================================

    private static List<SlotItem> BuildHalfBeatSlots(List<PerformanceEvent> notes, double halfBeatMs)
    {
        var slots = new List<SlotItem>();
        int cursorHalfBeat = 0;

        for (int n = 0; n < notes.Count; n++)
        {
            var note = notes[n];
            int noteHalfBeat = (int)Math.Floor(note.TimeMs / halfBeatMs + 1e-6);
            if (noteHalfBeat < cursorHalfBeat) noteHalfBeat = cursorHalfBeat;

            int restCount = noteHalfBeat - cursorHalfBeat;
            while (cursorHalfBeat < noteHalfBeat)
            {
                slots.Add(new SlotItem("0", false));
                cursorHalfBeat++;
            }

            int degree = ResolveDegree(note);
            int holdSlots = 0;
            if (note.Kind == MusicNoteKind.Hold && note.DurationMs > halfBeatMs * 1.25)
            {
                int totalHalfBeats = Math.Max(1, (int)Math.Round(note.DurationMs / halfBeatMs, MidpointRounding.AwayFromZero));
                holdSlots = Math.Max(0, totalHalfBeats - 1);
            }

            int nextHalfBeat = (n + 1 < notes.Count)
                ? Math.Max(noteHalfBeat + 1 + holdSlots, (int)Math.Floor(notes[n + 1].TimeMs / halfBeatMs + 1e-6))
                : int.MaxValue;

            bool touchesNext = holdSlots == 0 && nextHalfBeat == noteHalfBeat + 1;
            bool touchedByPrev = restCount == 0
                                 && slots.Count > 0
                                 && slots[^1].Token != "-"
                                 && slots[^1].Token != "0"
                                 && IsDegreeToken(slots[^1].Token);

            bool isLegato = touchesNext || touchedByPrev;

            if (isLegato && touchedByPrev && slots.Count > 0 && IsDegreeToken(slots[^1].Token))
            {
                slots[^1] = new SlotItem(slots[^1].Token, true);
            }

            slots.Add(new SlotItem(degree.ToString(CultureInfo.InvariantCulture), isLegato));
            cursorHalfBeat++;

            for (int i = 0; i < holdSlots; i++)
            {
                slots.Add(new SlotItem("-", false));
                cursorHalfBeat++;
            }
        }

        return slots;
    }

    private static bool IsConnectedSlot(List<SlotItem> slots, int index)
    {
        var item = slots[index];
        if (item.Token is "-" or "~" or "—") return true;
        if (!IsDegreeToken(item.Token)) return false;

        if (item.IsLegatoMember) return true;
        if (index + 1 < slots.Count && slots[index + 1].Token is "-" or "~" or "—") return true;
        return false;
    }

    private static bool IsDegreeToken(string token) => token.Length == 1 && token[0] is >= '1' and <= '7';

    private static int ResolveDegree(PerformanceEvent ev)
    {
        if (LaneToDegree.TryGetValue(ev.Key ?? "", out var deg)) return deg;
        if (!string.IsNullOrWhiteSpace(ev.Chord) &&
            int.TryParse(ev.Chord, NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) &&
            c is >= 1 and <= 7)
            return c;
        return 1;
    }

    private static bool TryReadMeta(string meta, string key, out string value)
    {
        int idx = meta.IndexOf(':');
        if (idx < 0) { value = ""; return false; }
        var prefix = meta[..idx].Trim();
        if (!string.Equals(prefix, key, StringComparison.OrdinalIgnoreCase)) { value = ""; return false; }
        value = meta[(idx + 1)..].Trim();
        return true;
    }

    private static int ParseBeatsPerBar(string? timeSignature)
    {
        if (!string.IsNullOrWhiteSpace(timeSignature))
        {
            var parts = timeSignature.Split('/');
            if (parts.Length >= 1 && int.TryParse(parts[0], out int top) && top is >= 1 and <= 16)
                return top;
        }
        return 4;
    }
}