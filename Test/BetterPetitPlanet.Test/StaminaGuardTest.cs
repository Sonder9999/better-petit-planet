using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class StaminaGuardTest
{
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void FoodBannerAndZeroGlyphSurviveHudScaling(int width, int height)
    {
        using var template = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Assets", "Common", "Templates", "stamina", "NoFood.png"));
        Assert.False(template.Empty());
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(45));
        Assert.False(StaminaWarningDetector.Detect(frame).IsNoFoodToast);
        using var banner = new Mat(frame, new Rect(870, 258, template.Width, template.Height));
        template.CopyTo(banner);
        Cv2.Ellipse(frame, new Point(1540, 862), new Size(7, 12), 0, 0, 360, Scalar.Red, 2);
        using var scaled = frame.Resize(new Size(width, height));
        var detected = StaminaWarningDetector.Detect(scaled);
        Assert.True(detected.IsNoFoodToast, detected.ToString());
        Assert.True(detected.IsPouchEmptyIcon, detected.ToString());
    }

    private static readonly StaminaWarningResult Zero = new(false, true, false, 0, 60, 0);

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{'AutoFishing':{'StaminaGuardEnabled':false}}", false)]
    [InlineData("{'General':{'StaminaGuardEnabled':null},'AutoFishing':{'StaminaGuardEnabled':false}}", false)]
    [InlineData("{'General':{'StaminaGuardEnabled':true},'AutoFishing':{'StaminaGuardEnabled':false}}", true)]
    [InlineData("{'AutoFishing':{'StaminaGuardEnabled':true},'General':{'StaminaGuardEnabled':false}}", false)]
    public void GeneralWinsAndSaveDropsLegacySwitch(string json, bool enabled)
    {
        var config = JsonConvert.DeserializeObject<AppConfig>(json)!;
        Assert.Equal(enabled, config.General.StaminaGuardEnabled);
        var saved = JObject.FromObject(config);
        Assert.Null(saved.SelectToken("AutoFishing.StaminaGuardEnabled"));
        Assert.Equal(enabled, saved.SelectToken("General.StaminaGuardEnabled")!.Value<bool>());
    }

    [Fact]
    public void MigratingLegacyProfilePreservesDeviceDelayAndNameplatePreferences()
    {
        var config = JsonConvert.DeserializeObject<AppConfig>("""
            {"General":{"DirectMlDeviceId":1,"AutoEatDelayMs":4200},
             "AutoFishing":{"StaminaGuardEnabled":false,"PatrolMode":"Coastal"},
             "Beachcombing":{"RequireBlueLocalNameplate":true}}
            """)!;
        var saved = JsonConvert.DeserializeObject<AppConfig>(JsonConvert.SerializeObject(config))!;
        Assert.False(saved.General.StaminaGuardEnabled);
        Assert.Equal(1, saved.General.DirectMlDeviceId);
        Assert.Equal(4200, saved.General.AutoEatDelayMs);
        Assert.Equal("Coastal", saved.AutoFishing.PatrolMode);
        Assert.Equal(NameplateColor.Blue, saved.General.NameplateColor);
    }

    [Fact]
    public void ConcurrentObserversProbeOncePerWindowAndInterval()
    {
        var sampler = new StaminaSampler();
        int probes = 0;
        StaminaSample Read(int window, long ms) => sampler.Read(window, null!, ms, _ =>
        {
            Interlocked.Increment(ref probes);
            return Zero;
        });
        Parallel.For(0, 16, _ => { Assert.Equal(Zero, Read(1, 0).Observation); });
        Assert.Equal(0, Read(1, 149).TickMs);
        Assert.Equal(1, probes);
        Assert.Equal(150, Read(1, 150).TickMs);
        Assert.Equal(151, Read(2, 151).TickMs);
        Assert.Equal(3, probes);
    }

    [Fact]
    public void DelaySurvivesBriefMissButRestartsAfterLongGap()
    {
        using var h = new Harness();
        h.Config.General.AutoEatDelayMs = 1000;
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(0));
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(300, zero: false));
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(801));
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(1500));
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(1801, canAct: false));
        Assert.Null(h.Scenes.ActiveTriggerSceneId);
        Assert.Equal(StaminaGuardResult.EatSubmitted, h.Step(2000));
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(2150, zero: false));
        Assert.Equal(StaminaGuardResult.Ready, h.Step(2801, zero: false));
        Assert.Equal(1, h.Taps);
    }

    [Fact]
    public void BriefMissDoesNotRestartDelay()
    {
        using var h = new Harness();
        h.Config.General.AutoEatDelayMs = 600;
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(0));
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(300, zero: false));
        Assert.Equal(StaminaGuardResult.EatSubmitted, h.Step(600));
    }

    [Fact]
    public void DelayedObservationCannotOverrideNewerFrame()
    {
        using var h = new Harness();
        Assert.Equal(StaminaGuardResult.Ready, h.Step(300, zero: false));
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(350, sampledAt: 150));
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(1500, sampledAt: 450));
        Assert.Equal(0, h.Taps);
    }

    [Fact]
    public void LosingLeaseDuringWalkStopDefersWithoutReleasingNewOwner()
    {
        using var h = new Harness();
        Assert.True(h.Scenes.TryAcquireTriggerLease("patrol"));
        int ended = -1;
        var result = h.Step(0, begin: () =>
        {
            h.Scenes.ReleaseTriggerLease("patrol");
            return h.Scenes.TryAcquireTriggerLease("other");
        }, end: ms => ended = ms);
        Assert.Equal(StaminaGuardResult.Deferred, result);
        Assert.Equal(0, ended);
        Assert.Equal(0, h.Taps);
        Assert.Equal("other", h.Scenes.ActiveTriggerSceneId);
    }

    [Fact]
    public void PatrolBorrowsOwnLeaseAndOtherScenesShareCooldown()
    {
        using var h = new Harness();
        Assert.True(h.Scenes.TryAcquireTriggerLease("patrol"));
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(0, scene: "other"));
        h.Scenes.SetExclusiveCapture("patrol", true);
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(150));
        h.Scenes.SetExclusiveCapture("patrol", false);
        Assert.Equal(StaminaGuardResult.EatSubmitted, h.Step(300));
        Assert.Equal("patrol", h.Scenes.ActiveTriggerSceneId);
        h.Scenes.ReleaseTriggerLease("patrol");
        Assert.Equal(StaminaGuardResult.CooldownActive, h.Step(10_299, scene: "other"));
        Assert.Equal(StaminaGuardResult.EatSubmitted, h.Step(10_449, scene: "other"));
        Assert.Null(h.Scenes.ActiveTriggerSceneId);
        Assert.Equal(2, h.Taps);
    }

    [Fact]
    public void HealthySamplesClearDelayedPressAndNoFoodBlocksRepeatedTaps()
    {
        using var h = new Harness();
        h.Config.General.AutoEatDelayMs = 600;
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(0));
        h.Step(150, zero: false);
        Assert.Equal(StaminaGuardResult.Ready, h.Step(300, zero: false));
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(650));
        Assert.Equal(StaminaGuardResult.OutOfFoodAbort, h.Step(800, noFood: true));
        Assert.Equal(StaminaGuardResult.OutOfFoodAbort, h.Step(1800));
        Assert.Equal(StaminaGuardResult.OutOfFoodAbort, h.Step(12000));
        h.Restart();
        Assert.Equal(StaminaGuardResult.WaitingTriggerDelay, h.Step(12200));
        Assert.Equal(0, h.Taps);
    }

    [Fact]
    public void DisabledCancelledAndNoFoodNeverSendInput()
    {
        using var h = new Harness();
        h.Config.General.StaminaGuardEnabled = false;
        Assert.Equal(StaminaGuardResult.Ready, h.Step(0));
        h.Config.General.StaminaGuardEnabled = true;
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(150, ct: new CancellationToken(true)));
        Assert.Equal(StaminaGuardResult.OutOfFoodAbort, h.Step(300, noFood: true));
        Assert.Equal(0, h.Taps);
        Assert.Null(h.Scenes.ActiveTriggerSceneId);
    }

    [Fact]
    public void RejectedInputReleasesTemporaryLeaseWithoutStartingCooldown()
    {
        using var h = new Harness();
        int ended = -1;
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(0, begin: () => false, end: ms => ended = ms));
        Assert.Equal(-1, ended);
        Assert.Null(h.Scenes.ActiveTriggerSceneId);
        h.Accept = false;
        Assert.Equal(StaminaGuardResult.Deferred, h.Step(150, begin: () => true, end: ms => ended = ms));
        Assert.Equal(0, ended);
        Assert.Null(h.Scenes.ActiveTriggerSceneId);
        h.Accept = true;
        Assert.Equal(StaminaGuardResult.EatSubmitted, h.Step(300));
        Assert.Equal(2, h.Taps);
    }

    private sealed class Harness : IConfigService, IDisposable
    {
        private readonly GameTaskManager _tasks;
        private readonly StaminaGuardController _guard;
        private long _now;
        public AutomationSceneCoordinator Scenes { get; }
        public AppConfig Config { get; } = new();
        public int Taps { get; private set; }
        public bool Accept { get; set; } = true;

        public Harness()
        {
            Config.General.AutoEatDelayMs = 0;
            var cache = new GameWindowDiscoveryCache(() => GameWindowDiscoverySnapshot.Empty,
                _ => false, _ => { }, () => _now, 0);
            var process = new GameProcessDetector(cache, () => 0, hwnd => hwnd, _ => 0);
            _tasks = new GameTaskManager(this, process, new TaskTriggerDispatcher());
            Scenes = new AutomationSceneCoordinator(_tasks);
            _guard = new StaminaGuardController(process, this, NullLogger.Instance, Scenes, _ =>
            {
                Assert.NotNull(Scenes.ActiveTriggerSceneId);
                Assert.False(Scenes.TryAcquireTriggerLease("competitor"));
                Taps++;
                return Accept;
            }, () => _now);
        }

        public void Restart() => _guard.SuspendConfirmation(recheckFood: true);

        public StaminaGuardResult Step(long ms, string scene = "patrol", bool zero = true,
            bool canAct = true, bool noFood = false, CancellationToken ct = default,
            Func<bool>? begin = null, Action<int>? end = null, long? sampledAt = null)
        {
            _now = ms;
            var obs = Zero with { IsPouchEmptyIcon = zero, IsNoFoodToast = noFood };
            return _guard.Evaluate(scene, new StaminaSample(1, sampledAt ?? ms, obs), canAct, ct, begin, end);
        }

        public void Save() { }
        public void Reload() { }
        public void Dispose()
        {
            Scenes.Dispose();
            _tasks.Dispose();
        }
    }
}
