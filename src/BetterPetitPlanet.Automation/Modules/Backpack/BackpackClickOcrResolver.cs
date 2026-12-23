using OpenCvSharp;
using static BetterPetitPlanet.Automation.Modules.Backpack.BackpackLayout;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

internal readonly record struct DetailGuard(bool HasOpenDetail, IconPreprocessor? LastClickedIcon);
internal readonly record struct ClickOcrResult(NameMatch Name, bool Confirmed, bool TimedOut);

internal interface IBackpackClickOcrResolver
{
    Task<ClickOcrResult> ResolveAsync(Mat frame, Mat slot, Point2d point, SlotKey key, IconPreprocessor icon,
        DetailGuard guard, BackpackDiagnostics log, CancellationToken token);
}

internal sealed class BackpackClickOcrResolver(IBackpackSession session, IBackpackCatalogProvider catalog,
    BackpackTextRecognizer ocr) : IBackpackClickOcrResolver
{
    private static string Clean(string? raw) =>
        raw?.Trim(' ', '·', '•', '.', '。', ':', '：') ?? string.Empty;

    private static Mat NameLine(Mat frame, int paddingDivisor = 8)
    {
        using var area = BackpackLayout.Detail.Crop(frame);
        using var gray = area.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var ink = gray.Threshold(143, 255, ThresholdTypes.BinaryInv);
        var text = Cv2.BoundingRect(ink);
        if (text.Width == 0) return area.Clone();
        int padding = Math.Max(2, area.Height / paddingDivisor);
        int left = Math.Max(0, text.Left - padding);
        int right = Math.Min(area.Width, text.Right + padding);
        return new Mat(area, new Rect(left, 0, right - left, area.Height));
    }

    public async Task<ClickOcrResult> ResolveAsync(Mat frame, Mat slot,
        Point2d point, SlotKey key, IconPreprocessor icon, DetailGuard guard, BackpackDiagnostics log, CancellationToken token)
    {
        using var before = session.Capture(token);
        var region = BackpackLayout.Slot(point);
        if (Difference(frame, before, BackpackLayout.Title) > 2 || Difference(frame, before, region) > 10)
            throw new InvalidDataException("Backpack changed before selection.");
        log.Fallback(key);
        bool alreadySelected = BackpackLayout.HasSelection(before, point);
        if (!alreadySelected) await session.ClickAsync(point, token).ConfigureAwait(false);
        await session.WaitAsync(150, token).ConfigureAwait(false);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            using var a = session.Capture(token);
            await session.WaitAsync(60, token).ConfigureAwait(false);
            using var b = session.Capture(token);
            if (Difference(frame, b, BackpackLayout.Title) > 2)
                throw new InvalidDataException("Backpack category changed during selection.");
            if (Difference(a, b, BackpackLayout.Detail) > 1 || Difference(a, b, BackpackLayout.Grid) > 1.5)
                continue;
            bool changedName = Difference(before, b, BackpackLayout.Detail) >= 1;
            bool changedPreview = Difference(before, b, BackpackLayout.Preview) >= 4 &&
                Difference(a, b, BackpackLayout.Preview) <= 1;
            bool selected = BackpackLayout.HasSelection(b, point);
            bool sameItemSelection = guard.LastClickedIcon != null && icon.Score(guard.LastClickedIcon) >= .82;
            bool detailReady = selected && (alreadySelected || changedName || changedPreview ||
                !guard.HasOpenDetail || sameItemSelection || (attempt >= 3 && Difference(before, b, BackpackLayout.Preview) < 1));
            if (!detailReady) continue;
            using var first = NameLine(a);
            using var second = NameLine(b);
            // Require agreement across two distinct stable frames.
            log.NameOcr(key);
            var name = catalog.Calibrate(key.TabId, await log.ReadAsync("detail", first,
                () => ocr.RecognizeAsync(first, token), key.TabId, key, slot).ConfigureAwait(false));
            var check = catalog.Calibrate(key.TabId, await log.ReadAsync("detailCheck", second,
                () => ocr.RecognizeAsync(second, token), key.TabId, key, slot).ConfigureAwait(false));
            bool confirmed = name.VerifiedFor(key.TabId) && check.VerifiedFor(key.TabId) &&
                name.CalibratedName == check.CalibratedName;
            // A narrow glyph can disappear at a particular resampling phase.
            // Only prefer the second crop when both reads name an exact catalog entry.
            if (!confirmed || name.MatchDistance > 0)
            {
                using var alternateA = NameLine(a, 3);
                using var alternateB = NameLine(b, 3);
                var retry = catalog.Calibrate(key.TabId, await ocr.RecognizeAsync(alternateA, token));
                var retryCheck = catalog.Calibrate(key.TabId, await ocr.RecognizeAsync(alternateB, token));
                if (retry.VerifiedFor(key.TabId) && retryCheck.VerifiedFor(key.TabId) &&
                    retry.MatchDistance == 0 && retryCheck.MatchDistance == 0 &&
                    retry.CalibratedName == retryCheck.CalibratedName)
                    (name, check, confirmed) = (retry, retryCheck, true);
            }
            // Some CJK glyphs are absent from the OCR alphabet. Require the same
            // suffix and an independent visual match on both stable frames.
            if (!confirmed && Clean(name.RawOcrText) is [var suffix] && Clean(check.RawOcrText) == suffix.ToString())
            {
                var candidates = catalog.ShortNamesEndingIn(key.TabId, suffix);
                if (BackpackGlyphMatcher.Match(first, candidates) is { } label &&
                    BackpackGlyphMatcher.Match(second, candidates) == label)
                {
                    name = check = new(name.RawOcrText, label, key.TabId, 0, MatchSource.Correction);
                    confirmed = true;
                }
            }
            string clean = Clean(name.RawOcrText);
            if (clean.Length is >= 2 and <= 40 && clean == Clean(check.RawOcrText) &&
                clean.Any(char.IsLetter) && clean.All(c => char.IsLetterOrDigit(c) || "·「」《》（）()-：:".Contains(c)) &&
                (!confirmed || name.MatchDistance > 0))
            {
                name = new(name.RawOcrText, clean, key.TabId, 0, MatchSource.Unlisted);
                confirmed = true;
            }
            log.Event("detail", new { key, name, check, confirmed, changedName, changedPreview, selected,
                sameItemSelection, review = confirmed ? null : log.Review("detail", second) });
            return new(name, confirmed, false);
        }
        log.Timeout(key);
        return new(new(null, null, null, null, MatchSource.Unknown), false, true);
    }
}
