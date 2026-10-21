// Only external configuration/data/UI/capture types are supplied here. None implements
// the ownership, scheduler, channel, trigger-state, or physical-key logic being tested.
// Unexercised process/capture/OCR boundaries fail closed if accidentally reached.
namespace BetterPetitPlanet.Core.Config
{
    public enum MusicInputMode { Keyboard, Mouse }
    public interface IConfigService { AppConfig Config { get; } }
    public sealed class AppConfig
    {
        public GeneralConfig General { get; } = new();
        public AutoPickConfig AutoPick { get; } = new();
    }
    public sealed class GeneralConfig { public bool RunInBackground { get; set; } }
    public sealed class AutoPickConfig
    {
        public bool Enabled { get; set; }
        public string OcrEngine { get; set; } = "NotUsed";
        public string PickKey { get; set; } = "F";
        public int CooldownMs { get; set; } = 50;
        public int PressDurationMs { get; set; } = 40;
        public bool FastPrescreenEnabled { get; set; }
        public double PrescreenMinScore { get; set; }
        public List<string> Whitelist { get; set; } = [];
        public List<string> Blacklist { get; set; } = [];
        public List<string> Keywords { get; set; } = [];
    }
}
namespace BetterPetitPlanet.Core.Process
{
    public sealed class GameProcessDetector
    {
        public bool IsGameForegroundCached() => throw new InvalidOperationException("Process discovery is excluded from this harness.");
    }
}
namespace OpenCvSharp
{
    public readonly record struct Rect(int X, int Y, int Width, int Height);
    public sealed class Mat : IDisposable
    {
        public Mat(Mat source, Rect roi) => throw new InvalidOperationException("Image processing is excluded from this harness.");
        public bool Empty() => throw new InvalidOperationException("Image processing is excluded from this harness.");
        public int Cols => throw new InvalidOperationException("Image processing is excluded from this harness.");
        public int Rows => throw new InvalidOperationException("Image processing is excluded from this harness.");
        public void Dispose() { }
    }
}
namespace BetterPetitPlanet.GameTask
{
    public interface ITaskTrigger { }
    public sealed class CaptureContent
    {
        public bool IsValid => throw new InvalidOperationException("Capture is excluded from this harness.");
        public int Width => throw new InvalidOperationException("Capture is excluded from this harness.");
        public int Height => throw new InvalidOperationException("Capture is excluded from this harness.");
        public IntPtr Hwnd => throw new InvalidOperationException("Capture is excluded from this harness.");
        public OpenCvSharp.Mat Frame => throw new InvalidOperationException("Capture is excluded from this harness.");
        public MemoryRoi GetRoi(OpenCvSharp.Rect roi) => throw new InvalidOperationException("Capture is excluded from this harness.");
    }
    public sealed class MemoryRoi : IDisposable
    {
        public OpenCvSharp.Mat Frame => throw new InvalidOperationException("Capture is excluded from this harness.");
        public void Dispose() { }
    }
    public sealed class GameTaskManager
    {
        public void AcquireSession(string name) => throw new InvalidOperationException("Capture sessions are excluded from this harness.");
        public void ReleaseSession(string name) => throw new InvalidOperationException("Capture sessions are excluded from this harness.");
    }
}
namespace BetterPetitPlanet.GameTask.AutoPick.Ocr
{
    public interface IOcrEngine { string Recognize(OpenCvSharp.Mat image); }
}
namespace BetterPetitPlanet.GameTask.AutoPick
{
    public sealed class ItemNameRecognitionService
    {
        public void TryQueue(OpenCvSharp.Mat image) => throw new InvalidOperationException("OCR is excluded from this harness.");
    }
    public static class PetitRoiCalculator
    {
        public static OpenCvSharp.Rect Calculate(int width, int height) => throw new InvalidOperationException("ROI calculation is excluded from this harness.");
    }
    public static class AutoPickPrescreener
    {
        public sealed record Result(bool CanContainPrompt, double Score, string Reason);
        public static Result Evaluate(OpenCvSharp.Mat image, string key, double score) => throw new InvalidOperationException("OCR is excluded from this harness.");
    }
}
namespace BetterPetitPlanet.GameTask.Music.Model
{
    public sealed class PetitSongMetadata { }
    public sealed class SongSectionMarker { }
}
namespace BetterPetitPlanet.GameTask.Music.Rendering
{
    internal static class MusicOverlayDiagnostics
    {
        internal enum Metric { SubmitMs }
        internal readonly struct Measurement : IDisposable { public void Dispose() { } }
        internal static Measurement Measure(Metric metric) => default;
    }
}
