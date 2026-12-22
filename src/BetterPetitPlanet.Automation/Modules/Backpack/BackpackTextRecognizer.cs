using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using OpenCvSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public sealed class BackpackTextRecognizer(DirectMLOCREngine engine, IConfigService config)
{
    public async Task<string?> RecognizeAsync(Mat image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (image.Empty()) return null;
        var text = engine.Recognize(image, "zh-Hans", config.Config.General.DirectMLDeviceId);
        if (!string.IsNullOrWhiteSpace(text)) return text.Trim();

        var fallback = OcrEngine.TryCreateFromLanguage(new Language("zh-Hans"))
            ?? OcrEngine.TryCreateFromUserProfileLanguages();
        if (fallback is null) throw new InvalidOperationException("BackpackOCRUnavailable");
        using var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        gray.GetArray(out byte[] pixels);
        using var writer = new DataWriter();
        writer.WriteBytes(pixels);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Gray8,
            gray.Width, gray.Height);
        var result = await fallback.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
        return result.Text.Trim();
    }
}
