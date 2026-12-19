using System.Diagnostics;
using System.Drawing;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Core.Vision;

namespace BetterPetitPlanet.AutoInstrument.Instruments;

public enum InstrumentDetectionCode { Absent, Ambiguous, Confirmed, TemplatesUnavailable }

public sealed record InstrumentDetection(InstrumentDetectionCode Code, string? InstrumentId, double Confidence,
    CaptureFrameInfo Frame);

public sealed class InstrumentDetector(ICaptureHub capture, IConfigService config, AppPathResolver paths,
    VisionOverrides overrides, InstrumentRegistry instruments)
{
    private const int ReferenceLeft = 500, ReferenceTop = 1100, Width = 775, Height = 125;
    public static AnchoredRect DetectionROI { get; } =
        InstrumentCoordinateService.ReferenceROI(ReferenceLeft, ReferenceTop, Width * 2, Height * 2);
    private static readonly Size SampleSize = new(Width, Height);
    private readonly AppDataCache<InstrumentTemplate?> _templates = new();

    public long CurrentGeneration => capture.CurrentGeneration;

    /// <summary>Reads one anchored ROI from a new publication for the given window.</summary>
    public InstrumentDetection? Detect(in GameWindowSnapshot window, long afterFrameSeq = 0)
    {
        if (!window.CanCapture || capture.TryAcquireLatestFrame(afterFrameSeq) is not { } pinned)
            return null;

        using (pinned)
        {
            var info = pinned.Info;
            if (info.WindowHandle != window.Handle || info.ProcessId != window.ProcessId ||
                info.ClientScreenRect != window.ClientScreenRect || info.DPIScale != window.DPIScale)
                return null;

            var roi = CoordinateMapper.ToClientPixels(DetectionROI, info.ClientScreenRect.Size);
            if (roi.IsEmpty || pinned.CaptureROI(roi, SampleSize) is not { } frame ||
                frame.Info != info || frame.Width != Width || frame.Height != Height ||
                capture.CurrentGeneration != info.Generation)
                return null;

            var detection = Classify(frame, config.Config.GetActiveClientProfile().ClientLocale ?? "common", overrides.Current);
            return capture.CurrentGeneration == info.Generation ? detection : null;
        }
    }

    private InstrumentDetection Classify(CaptureFrame frame, string locale, VisionThresholds rules)
    {
        var snapshot = paths.GetDataSnapshot();
        var gray = new byte[Width * Height];
        var pixels = frame.BGRAPixels;
        for (int i = 0; i < gray.Length; i++)
        {
            int src = i * 4;
            gray[i] = Luminance(pixels[src + 2], pixels[src + 1], pixels[src]);
        }

        double keyScore = instruments.KeyboardAnchors.Select(anchor => Match(snapshot, anchor, locale, gray) ?? 0)
            .OrderDescending().Take(2).Average();
        var candidates = new List<(string Id, double Score, int Hits)>();
        double threshold = rules.Number("instrument.featureThreshold", 0.58);
        int requiredHits = (int)rules.Number("instrument.requiredFeatureHits", 3, 2, 7);
        foreach (var profile in instruments.Profiles)
        {
            var scores = profile.Features.Select(anchor => Match(snapshot, anchor, locale, gray)).OfType<double>()
                .OrderDescending().ToArray();
            if (scores.Length < requiredHits)
                continue;
            // Use several independent glyphs so lighting and pressed lanes cannot decide the result by themselves.
            candidates.Add((profile.Id, scores.Take(requiredHits).Average(),
                scores.Count(score => score >= threshold)));
        }

        if (candidates.Count == 0)
            return new(InstrumentDetectionCode.TemplatesUnavailable, null, 0, frame.Info);

        var ordered = candidates.OrderByDescending(result => result.Score).ToArray();
        var best = ordered[0];
        double margin = best.Score - (ordered.Length > 1 ? ordered[1].Score : 0);
        if (best.Hits >= requiredHits && best.Score >= threshold && margin >= rules.Number("instrument.featureMargin", 0.15))
            return new(InstrumentDetectionCode.Confirmed, best.Id, best.Score, frame.Info);

        double absentThreshold = rules.Number("instrument.absentThreshold", 0.40);
        return new(Math.Max(keyScore, best.Score) < absentThreshold ? InstrumentDetectionCode.Absent :
            InstrumentDetectionCode.Ambiguous, null, best.Score, frame.Info);
    }

    private double? Match(AppDataSnapshot snapshot, InstrumentAnchor anchor, string locale, byte[] gray)
    {
        var template = _templates.Get($"{locale}/{anchor.Template}", snapshot, static (data, key) =>
        {
            int separator = key.IndexOf('/');
            return Load(data, key[(separator + 1)..], key[..separator]);
        });
        if (template is null)
            return null;

        int x = (int)Math.Round((anchor.ROI.X * InstrumentCoordinateService.ReferenceWidth - ReferenceLeft) / 2);
        int y = (int)Math.Round((anchor.ROI.Y * InstrumentCoordinateService.ReferenceHeight - ReferenceTop) / 2);
        return template.Match(gray, Width, Height, x, y);
    }

    private static InstrumentTemplate? Load(AppDataSnapshot snapshot, string name, string locale)
    {
        foreach (var path in snapshot.TemplateCandidates(locale, name))
        {
            try
            {
                using var file = File.OpenRead(path);
                using var bitmap = new Bitmap(file);
                if (bitmap.Width is < 2 or > 256 || bitmap.Height is < 2 or > 256)
                    throw new InvalidDataException("AutoInstrument.Template.InvalidDimensions");

                int width = bitmap.Width / 2, height = bitmap.Height / 2;
                var values = new double[width * height];
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    var pixel = bitmap.GetPixel(x * 2 + 1, y * 2 + 1);
                    values[y * width + x] = Luminance(pixel.R, pixel.G, pixel.B);
                }

                double mean = values.Average();
                double squareSum = 0;
                for (int i = 0; i < values.Length; i++)
                {
                    values[i] -= mean;
                    squareSum += values[i] * values[i];
                }
                if (squareSum > 0)
                    return new(width, height, values, squareSum);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Try the next game-client locale.
            }
            catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("AutoInstrument.TemplateUnavailable ErrorType={0}", error.GetType().Name);
            }
        }

        return null;
    }

    private static byte Luminance(byte red, byte green, byte blue) =>
        (byte)((77 * red + 150 * green + 29 * blue + 128) >> 8);

    private sealed record InstrumentTemplate(int Width, int Height, double[] Values, double Variance)
    {
        public double Match(byte[] gray, int stride, int rows, int x, int y)
        {
            double best = 0;
            const int tolerance = 4;
            for (int dy = -tolerance; dy <= tolerance; dy++)
            for (int dx = -tolerance; dx <= tolerance; dx++)
            {
                int left = x + dx, top = y + dy;
                if (left < 0 || top < 0 || left + Width > stride || top + Height > rows)
                    continue;
                int sum = 0, square = 0;
                double cross = 0;
                for (int row = 0; row < Height; row++)
                {
                    int source = (top + row) * stride + left;
                    int destination = row * Width;
                    for (int column = 0; column < Width; column++)
                    {
                        int value = gray[source + column];
                        sum += value;
                        square += value * value;
                        cross += value * Values[destination + column];
                    }
                }
                double variance = square - (double)sum * sum / Values.Length;
                if (variance > 0)
                    best = Math.Max(best, cross / Math.Sqrt(variance * Variance));
            }
            return Math.Min(best, 1);
        }
    }
}
