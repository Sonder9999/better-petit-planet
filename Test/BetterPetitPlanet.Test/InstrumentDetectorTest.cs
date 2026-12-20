using System;
using System.IO;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Service;
using BetterPetitPlanet.ViewModel.Pages;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public class InstrumentDetectorTest
{
    private class FakeConfigService : IConfigService
    {
        public AppConfig Config { get; set; } = new AppConfig();
        public void Save() { }
        public void Reload() { }
    }

    [Fact]
    public void TestInstrumentCoordinateService_BaseResolution()
    {
        var service = new InstrumentCoordinateService();

        // 2560x1440 base
        Assert.True(service.TryGetNoteCoordinate("1", 2560, 1440, out int x1, out int y1));
        Assert.Equal(598, x1);
        Assert.Equal(1230, y1);

        Assert.True(service.TryGetNoteCoordinate("A", 2560, 1440, out int xa, out int ya));
        Assert.Equal(598, xa);
        Assert.Equal(1230, ya);

        Assert.True(service.TryGetNoteCoordinate("7", 2560, 1440, out int x7, out int y7));
        Assert.Equal(1960, x7);
        Assert.Equal(1230, y7);

        Assert.True(service.TryGetNoteCoordinate("L", 2560, 1440, out int xl, out int yl));
        Assert.Equal(1960, xl);
        Assert.Equal(1230, yl);
    }

    [Fact]
    public void TestInstrumentCoordinateService_Scaling1080p()
    {
        var service = new InstrumentCoordinateService();

        // 1920x1080 (0.75x scaling)
        Assert.True(service.TryGetNoteCoordinate("1", 1920, 1080, out int x1, out int y1));
        int expectedX1 = (int)Math.Round(598.0 * 1920.0 / 2560.0);
        int expectedY1 = (int)Math.Round(1230.0 * 1080.0 / 1440.0);
        Assert.Equal(expectedX1, x1);
        Assert.Equal(expectedY1, y1);

        // Invalid key returns false
        Assert.False(service.TryGetNoteCoordinate("UNKNOWN", 1920, 1080, out _, out _));
    }

    [Fact]
    public void TestInstrumentDetector_Stage1_ShortCircuitOnBlank()
    {
        using var detector = new InstrumentDetector();

        // 黑色图像，key_A 匹配分数应极低，立刻短路返回
        using var blankMat = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(0, 0, 0));
        var result = detector.DetectFull(blankMat);

        Assert.False(result.IsDetected);
        Assert.Equal(InstrumentDetectionState.None, result.State);
        Assert.Equal("KeyAnchor", result.Stage);
        Assert.False(result.OcrInvoked);
        Assert.Equal("未检测到乐器", result.StatusSummary);
    }

    [Fact]
    public void TestInstrumentDetector_LockSafety_NotificationOutsideLock()
    {
        using var detector = new InstrumentDetector();
        bool eventFired = false;
        InstrumentDetectionResult? receivedResult = null;

        detector.DetectionUpdated += res =>
        {
            // 在事件回调内访问 detector.LatestResult，验证锁外通知不发生自死锁
            eventFired = true;
            receivedResult = res;
            Assert.NotNull(detector.LatestResult);
        };

        using var blankMat = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(0, 0, 0));
        var result = detector.DetectFull(blankMat);

        Assert.True(eventFired);
        Assert.Same(result, receivedResult);
    }

    [Fact]
    public void TestMusicConfig_MouseInputAndRestoreDefault()
    {
        var config = new MusicConfig();
        Assert.Equal(MusicInputMode.Keyboard, config.InputMode);
        Assert.False(config.RestoreMouseAfterClick);

        config.InputMode = MusicInputMode.Mouse;
        Assert.Equal(MusicInputMode.Mouse, config.InputMode);
    }

    [Fact]
    public void TestMusicPageViewModel_MouseInputDisplayText()
    {
        var configService = new FakeConfigService();
        var scoreParser = new PetitScoreParser();
        var libraryService = new MusicLibraryService(scoreParser, configService);
        var transports = new KeyInputTransports(new InstrumentCoordinateService(), configService);
        var playbackService = new MusicPlaybackService(configService, null!, transports);
        var vm = new MusicPageViewModel(configService, libraryService, playbackService, null, null);

        // 默认键盘
        Assert.False(vm.IsMouseInput);
        Assert.Equal("键盘", vm.InputModeDisplayText);

        // 切换为鼠标
        vm.IsMouseInput = true;
        Assert.Equal("鼠标", vm.InputModeDisplayText);
        Assert.Equal(MusicInputMode.Mouse, configService.Config.Music.InputMode);

        // 切回键盘
        vm.IsMouseInput = false;
        Assert.Equal("键盘", vm.InputModeDisplayText);
        Assert.Equal(MusicInputMode.Keyboard, configService.Config.Music.InputMode);
    }

    [Fact]
    public void TestMusicPageViewModel_DefaultsAndNormalization_SupportsMidiAndRejectsUnknown()
    {
        var configService = new FakeConfigService();
        // 模拟旧版或异常配置（未知乐器、未知格式）
        configService.Config.Music.SelectedInstrument = "unknown_inst";
        configService.Config.Music.SelectedFormat = "UNKNOWN_FORMAT";

        var scoreParser = new PetitScoreParser();
        var libraryService = new MusicLibraryService(scoreParser, configService);
        var transports = new KeyInputTransports(new InstrumentCoordinateService(), configService);
        var playbackService = new MusicPlaybackService(configService, null!, transports);
        var vm = new MusicPageViewModel(configService, libraryService, playbackService, null, null);

        Assert.Equal("全部乐器", vm.SelectedInstrument);
        Assert.Equal("全部格式", vm.SelectedFormat);
        Assert.Equal("全部乐器", vm.AvailableInstruments[0]);
        Assert.Contains("MIDI", vm.AvailableFormats);
        Assert.Contains("全部格式", vm.AvailableFormats);
        Assert.Contains("Petit JSON", vm.AvailableFormats);
        Assert.Equal("全部乐器", configService.Config.Music.SelectedInstrument);
        Assert.Equal("全部格式", configService.Config.Music.SelectedFormat);

        // 切换为 MIDI 格式应正常生效并写回配置
        vm.SelectedFormat = "MIDI";
        Assert.Equal("MIDI", vm.SelectedFormat);
        Assert.Equal("MIDI", configService.Config.Music.SelectedFormat);
    }

    [Fact]
    public void TestInstrumentCoordinateService_Non16By9WindowedScaling()
    {
        var service = new InstrumentCoordinateService();

        // 2K 窗口化最大化 (2560x1360): uiScale = 1360/1440, 底部居中
        Assert.True(service.TryGetNoteCoordinate("1", 2560, 1360, out int x1, out int y1));
        double uiScale = 1360.0 / 1440.0;
        int expectedX1 = (int)Math.Round(1280.0 + (598.0 - 1280.0) * uiScale);
        int expectedY1 = (int)Math.Round(1360.0 - (1440.0 - 1230.0) * uiScale);
        Assert.Equal(expectedX1, x1);
        Assert.Equal(expectedY1, y1);

        // 16:10 (2560x1600): uiScale = 1.0, 底部对齐
        Assert.True(service.TryGetNoteCoordinate("4", 2560, 1600, out int x4, out int y4));
        Assert.Equal(1280, x4);
        Assert.Equal(1600 - (1440 - 1230), y4);

        // ROI 在非 16:9 下有效且不越界
        var roi = InstrumentDetector.ComputeInstrumentRoi(2560, 1360);
        Assert.True(roi.X >= 0 && roi.Y >= 0);
        Assert.True(roi.X + roi.Width <= 2560);
        Assert.True(roi.Y + roi.Height <= 1360);
        Assert.True(x1 >= roi.X && x1 <= roi.X + roi.Width);
        Assert.True(y1 >= roi.Y && y1 <= roi.Y + roi.Height);
    }

    [Fact]
    public void TestHomePageViewModel_InitialButtonSymbolAndText()
    {
        var configService = new FakeConfigService();
        var vm = new HomePageViewModel(configService);

        Assert.False(vm.IsCapturing);
        Assert.Equal("启动", vm.CaptureButtonText);
        Assert.Equal(Wpf.Ui.Controls.SymbolRegular.Play24, vm.CaptureButtonSymbol);
    }

    [Fact]
    public void TestDirectMlOcrEngine_ConcurrentRecognize_ThreadSafe()
    {
        using var engine = new BetterPetitPlanet.GameTask.AutoPick.Ocr.DirectMlOcrEngine();
        if (!engine.IsAvailable) return;

        using var testMat = new Mat(48, 120, MatType.CV_8UC3, new Scalar(255, 255, 255));

        // 并发 10 个线程同时调用 Recognize，验证内部线程安全互斥锁生效，无 AccessViolation 异常
        System.Threading.Tasks.Parallel.For(0, 10, _ =>
        {
            var res = engine.Recognize(testMat);
            Assert.NotNull(res);
        });
    }
}
