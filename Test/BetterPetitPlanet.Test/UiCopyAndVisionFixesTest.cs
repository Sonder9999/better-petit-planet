using System;
using System.Collections.Generic;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Core.Services;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.ViewModel;
using BetterPetitPlanet.ViewModel.Pages;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Xunit;

namespace BetterPetitPlanet.Test;

public class UiCopyAndVisionFixesTest
{
    private sealed class StubConfigService : IConfigService
    {
        public AppConfig Config { get; } = new();
        public int SaveCount { get; private set; }
        public void Save() => SaveCount++;
        public void Reload() { }
    }

    private sealed class StubThemeService : IThemeService
    {
        public ApplicationTheme CurrentEffectiveTheme { get; private set; } = ApplicationTheme.Light;
        public string CurrentThemeMode { get; private set; } = "Light";
        public bool AutoSwitchByTime { get; private set; }
        public string CurrentBackdrop { get; private set; } = "None";
        public string EffectiveThemeDisplayLabel => CurrentEffectiveTheme == ApplicationTheme.Dark ? "深可可暗色" : "暖色浅色";

        public event EventHandler<ApplicationTheme>? ThemeChanged;

        public void Initialize() { }

        public void ApplyTheme(string themeMode, bool autoSwitchByTime, string backdrop)
        {
            CurrentThemeMode = themeMode;
            AutoSwitchByTime = autoSwitchByTime;
            CurrentBackdrop = backdrop;
            CurrentEffectiveTheme = string.Equals(themeMode, "Dark", StringComparison.OrdinalIgnoreCase)
                ? ApplicationTheme.Dark
                : ApplicationTheme.Light;
            ThemeChanged?.Invoke(this, CurrentEffectiveTheme);
        }

        public void ApplyWindowBackdrop(FluentWindow window) { }
        public void Dispose() { }
    }

    [Fact]
    public void FishingShadowDetector_GrasslandWithDarkSpots_RejectsNonWaterScene()
    {
        // Bright green grassland (HSV H~60, S~180, V~160) with dark spots that could look like fish shadows
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(45, 175, 55));
        Cv2.Ellipse(frame, new Point(640, 360), new Size(34, 14), 0, 0, 360, new Scalar(20, 45, 22), -1);
        Cv2.Ellipse(frame, new Point(520, 400), new Size(28, 12), 15, 0, 360, new Scalar(18, 40, 20), -1);

        using var detector = new FishingShadowDetector();
        var result = detector.Detect(frame);
        Assert.Equal(ShadowType.None, result.ShadowType);
        Assert.True(result.Candidates is null || result.Candidates.Count == 0);
    }

    [Fact]
    public void TriggerSettingsViewModel_KeywordDedup_Clear_AndResetDefaults()
    {
        var configService = new StubConfigService();
        using var vm = new TriggerSettingsPageViewModel(configService);

        Assert.NotEmpty(vm.WhitelistKeywords);
        Assert.NotEmpty(vm.BlacklistKeywords);

        // Add custom keyword and verify case-insensitive deduplication
        vm.NewWhitelistKeyword = "StarFruit";
        vm.AddWhitelistKeywordCommand.Execute(null);
        Assert.Contains("StarFruit", vm.WhitelistKeywords);

        int countBeforeDup = vm.WhitelistKeywords.Count;
        vm.NewWhitelistKeyword = "starfruit";
        vm.AddWhitelistKeywordCommand.Execute(null);
        Assert.Equal(countBeforeDup, vm.WhitelistKeywords.Count);

        // Clearing all whitelist keywords should persist empty list instead of refilling defaults on reload
        foreach (var kw in new List<string>(vm.WhitelistKeywords))
        {
            vm.RemoveWhitelistKeywordCommand.Execute(kw);
        }
        Assert.Empty(vm.WhitelistKeywords);
        Assert.NotNull(configService.Config.AutoPick.Whitelist);
        Assert.Empty(configService.Config.AutoPick.Whitelist!);

        using var reloadedVm = new TriggerSettingsPageViewModel(configService);
        Assert.Empty(reloadedVm.WhitelistKeywords);

        // Reset restores defaults
        reloadedVm.ResetKeywordsCommand.Execute(null);
        Assert.Equal(AutoPickConfig.DefaultWhitelist.Count, reloadedVm.WhitelistKeywords.Count);
        Assert.Equal(AutoPickConfig.DefaultBlacklist.Count, reloadedVm.BlacklistKeywords.Count);
    }

    [Fact]
    public void MainWindowViewModel_ToggleThemeCommand_SwitchesBetweenLightAndDark()
    {
        var configService = new StubConfigService();
        using var themeService = new StubThemeService();
        var vm = new MainWindowViewModel(configService, themeService);

        Assert.False(vm.IsDarkTheme);
        Assert.Equal(SymbolRegular.WeatherMoon24, vm.ThemeToggleIcon);

        vm.ToggleThemeCommand.Execute(null);
        Assert.True(vm.IsDarkTheme);
        Assert.Equal("Dark", configService.Config.General.ThemeMode);
        Assert.Equal(SymbolRegular.WeatherSunny24, vm.ThemeToggleIcon);

        vm.ToggleThemeCommand.Execute(null);
        Assert.False(vm.IsDarkTheme);
        Assert.Equal("Light", configService.Config.General.ThemeMode);
        Assert.Equal(SymbolRegular.WeatherMoon24, vm.ThemeToggleIcon);
    }

    [Fact]
    public void BetaServices_Descriptors_ReflectAccurateRecognitionAndAssistRoles()
    {
        var configService = new StubConfigService();
        var detector = new GameProcessDetector(configService);
        using var yolo = new YoloModelManager(NullLogger<YoloModelManager>.Instance);

        using var flower = new LiveAutoFlowerService(detector, yolo, NullLogger<LiveAutoFlowerService>.Instance);
        using var tree = new LiveAutoTreeService(detector, yolo, NullLogger<LiveAutoTreeService>.Instance);
        using var farm = new LiveTreeFlowerFarmService(detector, yolo, NullLogger<LiveTreeFlowerFarmService>.Instance);
        using var bug = new BugCatchingService(detector, NullLogger<BugCatchingService>.Instance);
        using var beach = new BeachcombingService(detector, NullLogger<BeachcombingService>.Instance);

        Assert.Equal("花田识别", flower.Descriptor.DisplayName);
        Assert.Equal("树木识别", tree.Descriptor.DisplayName);
        Assert.Equal("林花识别", farm.Descriptor.DisplayName);
        Assert.Equal("捉虫辅助", bug.Descriptor.DisplayName);
        Assert.Equal("赶海辅助", beach.Descriptor.DisplayName);
    }
}
