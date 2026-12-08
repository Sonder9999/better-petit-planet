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
/// 简谱文本 / 图片导出与导入。约定格式：
///   1~7  = do~ti，映射到 lane A/S/D/F/J/K/L（游戏只有 7 个白键，无八度）
///   -    = 延长前一音符 1 拍（Hold 持续）
///   0/.  = 休止 1 拍
///   |    = 小节线（不影响时间，仅排版）
///   #    = 注释行；# Title: / # Artist: / # BPM: / # TimeSignature: / # Instrument: / # Key: / # Version: 用于元数据
/// </summary>
public static class SimpleScoreService
{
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

    // ============================================================
    // 导出 TXT
    // ============================================================

    // ============================================================
    // 导出 TXT（默认每行 8 拍）
    // ============================================================

    public static string ExportToText(
        PerformanceTimeline timeline,
        double bpm,
        string timeSignature,
        int beatsPerLine = 8)
    {
        beatsPerLine = Math.Clamp(beatsPerLine, 1, 64);
        var meta = timeline?.Metadata;
        if (timeline?.Events == null || timeline.Events.Count == 0)
        {
            var emptySb = new StringBuilder();
            WriteMetadataHeader(emptySb, meta, bpm, timeSignature);
            emptySb.AppendLine();
            emptySb.AppendLine("# 空曲谱");
            return emptySb.ToString();
        }

        double beatMs = 60000.0 / Math.Clamp(bpm, 30.0, 400.0);
        int beatsPerBar = ParseBeatsPerBar(timeSignature);
        var notes = timeline.Events.OrderBy(e => e.TimeMs).ToList();
        var tokens = BuildTokens(notes, beatMs);

        var sb = new StringBuilder();
        WriteMetadataHeader(sb, meta, bpm, timeSignature);
        sb.AppendLine();

        for (int i = 0; i < tokens.Count; i++)
        {
            int beatIndexInLine = i % beatsPerLine;
            sb.Append(tokens[i]);
            sb.Append(' ');

            // 按拍号画小节线（例如 4/4 拍每 4 拍一个 |）
            if ((i + 1) % beatsPerBar == 0)
            {
                sb.Append("| ");
            }

            // 每满 beatsPerLine（默认 8 拍）换一行
            if (beatIndexInLine == beatsPerLine - 1)
            {
                sb.AppendLine();
            }
        }

        if (tokens.Count % beatsPerLine != 0)
        {
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void WriteMetadataHeader(
        StringBuilder sb,
        PetitSongMetadata? meta,
        double bpm,
        string timeSignature)
    {
        sb.AppendLine("# 简谱文本格式 v1（游戏竖笛：C4–B4 七个白键，无八度）");
        sb.AppendLine($"# Title: {meta?.Title ?? "未命名曲谱"}");
        sb.AppendLine($"# Artist: {meta?.Artist ?? "Unknown"}");
        sb.AppendLine($"# BPM: {bpm.ToString("0.##", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"# TimeSignature: {timeSignature}");
        sb.AppendLine($"# Instrument: {meta?.Instrument ?? "Recorder"}");
        sb.AppendLine($"# Key: {meta?.Key ?? "C"}");
        sb.AppendLine($"# Version: {meta?.Version ?? "1.0.0"}");
    }

    // ============================================================
    // 导出 PNG
    // ============================================================

    // ============================================================
    // 导出 PNG（默认每行 8 拍）
    // ============================================================

    public static void ExportToImage(
        PerformanceTimeline timeline,
        double bpm,
        string timeSignature,
        string filePath,
        int beatsPerLine = 8)
    {
        beatsPerLine = Math.Clamp(beatsPerLine, 1, 64);
        double beatMs = 60000.0 / Math.Clamp(bpm, 30.0, 400.0);
        int beatsPerBar = Math.Max(1, ParseBeatsPerBar(timeSignature));
        var notes = timeline?.Events?.OrderBy(e => e.TimeMs).ToList() ?? [];
        var tokens = BuildTokens(notes, beatMs);

        // 固定按每行 beatsPerLine（默认 8 拍）切行
        var lines = new List<List<string>>();
        var current = new List<string>();
        foreach (var t in tokens)
        {
            current.Add(t);
            if (current.Count == beatsPerLine)
            {
                lines.Add(current);
                current = new List<string>();
            }
        }
        if (current.Count > 0)
        {
            while (current.Count < beatsPerLine) current.Add("0");
            lines.Add(current);
        }
        if (lines.Count == 0)
        {
            lines.Add(Enumerable.Repeat("0", beatsPerLine).ToList());
        }

        // 排版参数
        const double titleFontSize = 28;
        const double headerFontSize = 14;
        const double noteFontSize = 26;
        const double charWidth = noteFontSize * 1.35;
        const double barPadding = noteFontSize * 0.9;
        const double lineHeight = noteFontSize * 2.2;
        const double margin = 44;
        const double dpi = 96.0;

        int maxBarsPerLine = Math.Max(1, (beatsPerLine + beatsPerBar - 1) / beatsPerBar);
        double contentWidth = beatsPerLine * charWidth + barPadding * maxBarsPerLine;
        double width = Math.Max(880, contentWidth + margin * 2);
        double height = margin * 2
                      + titleFontSize * 1.7
                      + headerFontSize * 1.7 * 2
                      + lines.Count * lineHeight
                      + 40;

        var bgBrush = new SolidColorBrush(Color.FromRgb(252, 251, 247));
        var titleBrush = new SolidColorBrush(Color.FromRgb(28, 28, 28));
        var bodyBrush = new SolidColorBrush(Color.FromRgb(80, 80, 80));
        var noteBrush = new SolidColorBrush(Color.FromRgb(30, 30, 30));
        var lineBrush = new SolidColorBrush(Color.FromRgb(160, 60, 40));

        var titleTypeface = new Typeface("Microsoft YaHei UI");
        var headerTypeface = new Typeface("Microsoft YaHei UI");
        var noteTypeface = new Typeface("Consolas");

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, width, height));

            var titleText = new FormattedText(
                timeline?.Metadata?.Title ?? "简谱",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                titleTypeface,
                titleFontSize,
                titleBrush,
                dpi);
            dc.DrawText(titleText, new Point(margin, margin));

            var headerLine1 = $"BPM {bpm.ToString("0.##", CultureInfo.InvariantCulture)}   "
                            + $"{timeSignature}   "
                            + $"Key {timeline?.Metadata?.Key ?? "C"}   "
                            + $"Instrument {timeline?.Metadata?.Instrument ?? "Recorder"}";
            var header1 = new FormattedText(
                headerLine1,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                headerTypeface,
                headerFontSize,
                bodyBrush,
                dpi);
            dc.DrawText(header1, new Point(margin, margin + titleFontSize * 1.6));

            var headerLine2 = $"Artist {timeline?.Metadata?.Artist ?? "Unknown"}   "
                            + $"Version {timeline?.Metadata?.Version ?? "1.0.0"}";
            var header2 = new FormattedText(
                headerLine2,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                headerTypeface,
                headerFontSize,
                bodyBrush,
                dpi);
            dc.DrawText(header2, new Point(margin, margin + titleFontSize * 1.6 + headerFontSize * 1.7));

            for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
            {
                double lineTop = margin
                               + titleFontSize * 1.6
                               + headerFontSize * 1.7 * 2
                               + lineIdx * lineHeight;
                var line = lines[lineIdx];

                for (int i = 0; i < line.Count; i++)
                {
                    int completedBarsBefore = i / beatsPerBar;
                    double cellX = margin + i * charWidth + completedBarsBefore * barPadding;
                    var token = line[i];
                    var brush = token is "-" or "0" ? bodyBrush : noteBrush;

                    var ft = new FormattedText(
                        token,
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        noteTypeface,
                        noteFontSize,
                        brush,
                        dpi);

                    double drawX = cellX + (charWidth - ft.Width) / 2;
                    dc.DrawText(ft, new Point(drawX, lineTop + (lineHeight - ft.Height) / 2));
                }

                int barsInLine = (line.Count + beatsPerBar - 1) / beatsPerBar;
                for (int b = 1; b <= barsInLine; b++)
                {
                    int beatsInThisBar = Math.Min(beatsPerBar, line.Count - (b - 1) * beatsPerBar);
                    double barX = margin
                                  + b * beatsPerBar * charWidth
                                  + (b - 1) * barPadding
                                  + barPadding * 0.5;
                    if (beatsInThisBar < beatsPerBar)
                    {
                        barX = margin
                               + line.Count * charWidth
                               + (b - 1) * barPadding
                               + barPadding * 0.5;
                    }
                    dc.DrawRectangle(lineBrush, null, new Rect(barX, lineTop + 4, 1.6, noteFontSize + 10));
                }
            }
        }

        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width),
            (int)Math.Ceiling(height),
            dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    // ============================================================
    // 导入 TXT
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

        var tokens = new List<string>();
        foreach (var line in contentLines)
            tokens.AddRange(line.Split(new[] { ' ', '\t', '|' }, StringSplitOptions.RemoveEmptyEntries));

        int cursorBeat = 0;
        PerformanceEvent? lastEvent = null;

        foreach (var token in tokens)
        {
            if (token.Length == 0) continue;
            char first = token[0];

            if (first is '-' or '—' or '－')
            {
                if (lastEvent != null)
                {
                    lastEvent.DurationMs += (int)Math.Round(beatMs);
                    lastEvent.Kind = MusicNoteKind.Hold;
                }
                cursorBeat++;
                continue;
            }

            if (first is '0' or '.' or '_' or '休')
            {
                cursorBeat++;
                continue;
            }

            if (first is >= '1' and <= '7')
            {
                int degree = first - '0';
                var ev = new PerformanceEvent
                {
                    NoteId = Guid.NewGuid().ToString("N")[..8],
                    TimeMs = (int)Math.Round(cursorBeat * beatMs),
                    Key = DegreeToLane[degree],
                    DurationMs = (int)Math.Max(45, beatMs / 4),
                    Kind = MusicNoteKind.Tap,
                    Chord = degree.ToString(CultureInfo.InvariantCulture),
                    Lyric = token.Length > 1 ? token[1..].Trim() : null,
                };
                result.Events.Add(ev);
                lastEvent = ev;
                cursorBeat++;
            }
            // 未知 token 忽略
        }

        return result;
    }

    // ============================================================
    // 内部工具
    // ============================================================

    private static List<string> BuildTokens(List<PerformanceEvent> notes, double beatMs)
    {
        var tokens = new List<string>();
        int cursorBeat = 0;

        foreach (var note in notes)
        {
            int noteBeat = (int)Math.Round(note.TimeMs / beatMs, MidpointRounding.AwayFromZero);
            if (noteBeat < cursorBeat) noteBeat = cursorBeat;

            while (cursorBeat < noteBeat)
            {
                tokens.Add("0");
                cursorBeat++;
            }

            int degree = ResolveDegree(note);
            tokens.Add(degree.ToString(CultureInfo.InvariantCulture));
            cursorBeat++;

            if (note.Kind == MusicNoteKind.Hold)
            {
                int holdBeats = Math.Max(1, (int)Math.Round(note.DurationMs / beatMs, MidpointRounding.AwayFromZero));
                for (int i = 1; i < holdBeats; i++)
                {
                    tokens.Add("-");
                    cursorBeat++;
                }
            }
        }

        return tokens;
    }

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