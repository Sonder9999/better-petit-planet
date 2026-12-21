using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Backpack;

public readonly record struct DetailGuard(bool HasOpenDetail, IconPreprocessor? LastClickedIcon);

public readonly record struct ClickOcrResult(NameMatch Name, bool Confirmed, bool TimedOut);

/// <summary>
/// Standalone visual icon recognition module (offline template dataset + learned runtime prototypes).
/// Independent of clicking and OCR; gracefully returns unaccepted matches when no dataset is present.
/// </summary>
public interface IBackpackIconRecognizer
{
    int DatasetTemplateCount { get; }
    int RuntimePrototypeCount { get; }
    IconPreprocessor ExtractFeature(Mat slot);
    IconMatch Match(BackpackTab tab, StarRating rating, IconPreprocessor icon);
    bool Learn(ItemIdentity item, IconPreprocessor icon);
}

public sealed class BackpackIconRecognizer(BackpackIconLibrary library) : IBackpackIconRecognizer
{
    public int DatasetTemplateCount => library.DatasetTemplateCount;
    public int RuntimePrototypeCount => library.RuntimePrototypeCount;
    public IconPreprocessor ExtractFeature(Mat slot) => library.ExtractFeature(slot);
    public IconMatch Match(BackpackTab tab, StarRating rating, IconPreprocessor icon) => library.Match(tab, rating, icon);
    public bool Learn(ItemIdentity item, IconPreprocessor icon) => library.Learn(item, icon);
}

/// <summary>
/// Standalone click + detail-panel OCR recognition module.
/// Independent of the offline icon dataset; calibrates against catalog when available,
/// and falls back to two-frame agreed OCR text when no catalog is loaded.
/// </summary>
internal interface IBackpackClickOcrResolver
{
    Task<ClickOcrResult> ResolveByClickAsync(
        Mat frame,
        Mat slot,
        Point2d point,
        SlotKey key,
        IconPreprocessor icon,
        DetailGuard guard,
        BackpackDiagnostics log,
        CancellationToken token);
}

internal sealed class BackpackClickOcrResolver(
    IBackpackSession session,
    IBackpackCatalogProvider catalog,
    ICollectibleTextRecognizer ocr) : IBackpackClickOcrResolver
{
    private bool IsCatalogEmpty =>
        catalog is BackpackCatalog c && c.GameTableItemsLoaded == 0 && c.Counts.Values.All(v => v == 0);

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

    public async Task<ClickOcrResult> ResolveByClickAsync(
        Mat frame,
        Mat slot,
        Point2d point,
        SlotKey key,
        IconPreprocessor icon,
        DetailGuard guard,
        BackpackDiagnostics log,
        CancellationToken token)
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
            log.NameOcr(key);

            string? rawFirst = await log.ReadAsync("detail", first,
                () => ocr.RecognizeAsync(first, token), key.TabId, key, slot).ConfigureAwait(false);
            string? rawSecond = await log.ReadAsync("detailCheck", second,
                () => ocr.RecognizeAsync(second, token), key.TabId, key, slot).ConfigureAwait(false);

            var name = catalog.Calibrate(key.TabId, rawFirst);
            var check = catalog.Calibrate(key.TabId, rawSecond);
            bool confirmed = name.VerifiedFor(key.TabId) && check.VerifiedFor(key.TabId) &&
                name.CalibratedName == check.CalibratedName;

            // A narrow glyph can disappear at a particular resampling phase.
            // Only prefer the second crop when both reads name an exact catalog entry.
            if (!confirmed || name.MatchDistance > 0)
            {
                using var alternateA = NameLine(a, 3);
                using var alternateB = NameLine(b, 3);
                var retry = catalog.Calibrate(key.TabId, await ocr.RecognizeAsync(alternateA, token).ConfigureAwait(false));
                var retryCheck = catalog.Calibrate(key.TabId, await ocr.RecognizeAsync(alternateB, token).ConfigureAwait(false));
                if (retry.VerifiedFor(key.TabId) && retryCheck.VerifiedFor(key.TabId) &&
                    retry.MatchDistance == 0 && retryCheck.MatchDistance == 0 &&
                    retry.CalibratedName == retryCheck.CalibratedName)
                    (name, check, confirmed) = (retry, retryCheck, true);
            }

            // Decoupled fallback: when no offline catalog is loaded, accept clean two-frame agreed OCR text directly.
            if (!confirmed && IsCatalogEmpty)
            {
                string clean1 = CleanRawOcrName(rawFirst);
                string clean2 = CleanRawOcrName(rawSecond);
                if (clean1.Length is >= 2 and <= 40 && string.Equals(clean1, clean2, StringComparison.Ordinal) &&
                    clean1.Any(char.IsLetter) && clean1.All(c => char.IsLetterOrDigit(c) || "·「」《》（）()-：:".Contains(c)))
                {
                    name = new NameMatch(rawFirst, clean1, key.TabId, 0, MatchSource.Unlisted);
                    confirmed = true;
                }
            }

            log.Event("detail", new
            {
                key, name, check, confirmed, changedName, changedPreview, selected,
                sameItemSelection, review = confirmed ? null : log.Review("detail", second)
            });
            return new ClickOcrResult(name, confirmed, false);
        }

        log.Timeout(key);
        return new ClickOcrResult(new(null, null, null, null, MatchSource.Unknown), false, true);
    }

    internal static string CleanRawOcrName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return CollectibleOcrCorrectionMap.Empty.Normalize(raw).Trim(' ', '·', '•', '.', '。', ':', '：');
    }

    private static double Difference(Mat a, Mat b, RelativeRegion region)
    {
        using var left = region.Crop(a);
        using var right = region.Crop(b);
        return BackpackLayout.Difference(left, right);
    }
}
