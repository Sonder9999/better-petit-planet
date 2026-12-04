// Only external configuration/data/UI/capture types are supplied here. None implements
// the ownership, scheduler, channel, trigger-state, or physical-key logic being tested.
// Unexercised process/capture/OCR boundaries fail closed if accidentally reached.
namespace BetterPetitPlanet.Core.Config
{
    public enum MusicInputMode { Keyboard, Mouse }
    public interface IConfigService { AppConfig Config { get; } void Save() { } }
    public sealed class AppConfig
    {
        public GeneralConfig General { get; } = new();
        public AutoPickConfig AutoPick { get; } = new();
        public MusicConfig Music { get; } = new();
    }
    public sealed class GeneralConfig { public bool RunInBackground { get; set; } public int ShutdownBudgetMs { get; set; } = 2000; }
    public sealed class MusicConfig
    {
        public double PlaybackSpeed { get; set; } = 1;
        public MusicInputMode InputMode { get; set; }
        public bool RestoreMouseAfterClick { get; set; }
        public bool AutoFocusGameOnPlayback { get; set; }
    }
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
        public bool ActivateGameWindow() => throw new InvalidOperationException("Window activation is excluded from this harness.");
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
        public void RequestStop(long deadlineMs) => throw new InvalidOperationException("Capture stop is excluded from this harness.");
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
    public sealed class PetitSongMetadata { public string Title { get; set; } = "Memory score"; }
    public sealed class SongSectionMarker { }
}
namespace BetterPetitPlanet.GameTask.Music.Service
{
    // No native Hook implementation is compiled into the harness. Accidental use
    // of the default boundary fails before any operating-system call can occur.
    internal sealed class MusicInputHookNative : IMusicInputHookNative
    {
        public IntPtr Install(MusicKeyboardHookCallback callback) => throw new InvalidOperationException("Real hook installation is excluded.");
        public bool Uninstall(IntPtr hook) => throw new InvalidOperationException("Real hook removal is excluded.");
        public MusicKeyboardHookData ReadKeyboardData(IntPtr data) => throw new InvalidOperationException("Real hook data is excluded.");
        public IntPtr CallNext(IntPtr hook, int code, IntPtr message, IntPtr data) => throw new InvalidOperationException("Real hook chaining is excluded.");
    }
    public static class MusicCaptureObserver
    {
        public static double MonotonicMs => Environment.TickCount64;
    }
    public sealed class InstrumentDetector { }
    public sealed class InstrumentCoordinateService
    {
        public bool TryGetNoteCoordinate(string key, int width, int height, out int x, out int y)
        { x = 100; y = 100; return true; }
    }
    internal sealed class MusicGameTarget(BetterPetitPlanet.Core.Process.GameProcessDetector detector)
    {
        public IntPtr CurrentHandle { get { _ = detector; return new(42); } }
        public bool IsForeground => true;
    }
    // Score conversion and logging are outside input-safety verification. Legal
    // in-memory timelines pass through; no score algorithm is claimed as tested.
    public static class ScoreNormalizer
    {
        public static Model.PerformanceTimeline CopyTimeline(Model.PerformanceTimeline timeline) => timeline;
    }
    internal sealed class MusicSessionLogger : Microsoft.Extensions.Logging.ILogger<MusicPlaybackService>, IDisposable
    {
        public const int SchedulingEvent = 1, ReleaseEventBase = 2;
        public MusicSessionLogger(Microsoft.Extensions.Logging.ILogger<MusicPlaybackService> logger, int capacity) { }
        public Task Completion => Task.CompletedTask;
        public void RequestCompletion(long deadlineMs) { }
        public void Dispose() { }
    }
}
namespace BetterPetitPlanet.GameTask.Music.Rendering
{
    internal static class MusicOverlayDiagnostics
    {
        internal enum Metric { SubmitMs, InputDownLateSongMs, InputUpLateSongMs }
        internal static bool Enabled => false;
        internal static void Record(Metric metric, double value, double expected) { }
        internal readonly struct Measurement : IDisposable { public void Dispose() { } }
        internal static Measurement Measure(Metric metric) => default;
    }
}
