using System;
using System.Drawing;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoDialogue;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class AutoDialogueAndCapturePolicyTest
{
    private sealed class MemoryConfigService : IConfigService
    {
        public AppConfig Config { get; } = new();
        public void Save() { }
        public void Reload() { }
        public Task SaveAsync() => Task.CompletedTask;
    }

    [Fact]
    public void WorldMapUsesScannerControlsAndBlocksDialogue()
    {
        using var frame = new Mat(540, 960, MatType.CV_8UC3, new Scalar(65, 65, 65));
        Cv2.Rectangle(frame, new Rect(830, 17, 55, 27), new Scalar(0, 200, 255), -1);
        Assert.True(GameTask.MapScanner.MapUiInspector.InspectMapUi(frame, new()).IsMapScreen);
        Assert.Equal(GameSceneState.WorldMap, SceneStateDetector.Detect(frame, new()).State);
        Assert.True(new GameTask.Navigation.V2.Localization.MapZoomReader().IsMapOpen(frame));
    }

    [Fact]
    public void Defaults_AutoDialogueAndAutoStartCapture_AreDisabled()
    {
        var cfg = new AppConfig();
        Assert.False(cfg.AutoDialogue.Enabled);
        Assert.False(cfg.AutoDialogue.SkipNewSpeciesPopup);
        Assert.False(cfg.General.AutoStartCapture);
    }

    [Fact]
    public void SceneStateDetector_FullScreenCreamTaskPanel_IsClassifiedAsMenuNotDialogue()
    {
        // Simulate a 1920x1080 task/menu screen: large cream panel covering middle and bottom (DialogueRoi)
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(40, 45, 50));
        // Cream BGR matching HSV ~(24, 30, 240) -> B=212, G=232, R=242
        Cv2.Rectangle(frame, new Rect(180, 120, 1560, 920), new Scalar(212, 232, 242), thickness: -1);

        var result = SceneStateDetector.Detect(frame, new ToolWheelResult());

        Assert.Equal(GameSceneState.MenuOrConfig, result.State);
    }

    [Fact]
    public void SceneStateDetector_BottomDialogueBoxWithText_IsClassifiedAsDialogueOrNewSpecies()
    {
        // Simulate a 1920x1080 scene with dark/greenish world background and only the bottom dialogue box
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(60, 110, 75));
        Cv2.Rectangle(frame, new Rect(580, 815, 760, 205), new Scalar(212, 232, 242), thickness: -1);
        // Dark dialogue text strokes inside DialogueRoi so it isn't 100% blank solid fill
        Cv2.Rectangle(frame, new Rect(680, 880, 320, 18), new Scalar(45, 50, 60), thickness: -1);
        Cv2.Rectangle(frame, new Rect(680, 920, 240, 18), new Scalar(45, 50, 60), thickness: -1);

        var result = SceneStateDetector.Detect(frame, new ToolWheelResult());

        Assert.Equal(GameSceneState.DialogueOrNewSpecies, result.State);
    }

    [Fact]
    public void AutoDialogueTrigger_RespectsDefaultOff_AndEntersBackoffAfterMaxClicks()
    {
        var config = new MemoryConfigService();
        config.Config.AutoDialogue.ClickIntervalMs = 100;
        config.Config.AutoDialogue.MaxConsecutiveClicks = 3;
        config.Config.AutoDialogue.FailureBackoffMs = 3000;

        var process = new GameProcessDetector(config);
        long nowMs = 1000;
        int clickCount = 0;

        using var trigger = new AutoDialogueTrigger(
            config,
            process,
            tryLeftClick: _ => { clickCount++; return true; },
            clockMs: () => nowMs,
            isForeground: () => true);

        using var dialogueFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(60, 110, 75));
        Cv2.Rectangle(dialogueFrame, new Rect(580, 815, 760, 205), new Scalar(212, 232, 242), thickness: -1);
        Cv2.Rectangle(dialogueFrame, new Rect(680, 880, 320, 18), new Scalar(45, 50, 60), thickness: -1);

        // Disabled by default -> zero clicks
        using (var content = new CaptureContent(dialogueFrame.Clone(), IntPtr.Zero, new Rectangle(0, 0, 1920, 1080)))
        {
            trigger.OnCapture(content);
        }
        Assert.Equal(0, clickCount);

        // Enable -> clicks up to MaxConsecutiveClicks (3), then backs off
        config.Config.AutoDialogue.SkipNewSpeciesPopup = true;
        trigger.IsEnabled = true;
        for (int i = 0; i < 6; i++)
        {
            nowMs += 150;
            using var content = new CaptureContent(dialogueFrame.Clone(), IntPtr.Zero, new Rectangle(0, 0, 1920, 1080));
            trigger.OnCapture(content);
        }
        Assert.Equal(3, clickCount);

        // After backoff expires, allows a new round
        nowMs += 3500;
        using (var content = new CaptureContent(dialogueFrame.Clone(), IntPtr.Zero, new Rectangle(0, 0, 1920, 1080)))
        {
            trigger.OnCapture(content);
        }
        Assert.Equal(4, clickCount);
    }

    [Fact]
    public void CollectiblePopupDetector_DetectsBothStackedLeftRows()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(220, 220, 220));
        foreach (var slotRoi in CollectiblePopupDetector.SlotRois)
        {
            var r = slotRoi.ToPixelRect(1920, 1080);
            // Dark translucent pill background
            Cv2.Rectangle(frame, new Rect(r.X, r.Y, r.Width, r.Height), new Scalar(45, 50, 55), thickness: -1);
            // Bright white text strokes inside the text band (y+24..y+58 in 336x75 normalized coords)
            int textY = r.Y + (int)Math.Round(r.Height * 0.42);
            int textX = r.X + (int)Math.Round(r.Width * 0.26);
            for (int c = 0; c < 5; c++)
            {
                Cv2.Rectangle(frame, new Rect(textX + c * 22, textY, 16, 20), new Scalar(245, 245, 245), thickness: 2);
                Cv2.Line(frame, new OpenCvSharp.Point(textX + c * 22 + 3, textY + 10),
                    new OpenCvSharp.Point(textX + c * 22 + 13, textY + 10), new Scalar(245, 245, 245), 2);
            }
        }

        var result = CollectiblePopupDetector.Detect(frame);

        Assert.True(result.HasPopup);
        Assert.NotNull(result.Slots);
        Assert.Equal(2, result.Slots!.Count);
        Assert.True(result.Slots[0].HasPopup);
        Assert.True(result.Slots[1].HasPopup);
        Assert.True(result.Slots[1].TextRect.Y > result.Slots[0].TextRect.Y);
    }
}
