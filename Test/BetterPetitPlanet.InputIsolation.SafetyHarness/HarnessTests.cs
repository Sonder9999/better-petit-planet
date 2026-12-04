using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoPick;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.GameTask.Music.Service;
using Vanara.PInvoke;

internal static class HarnessTests
{
    private static readonly IntPtr Target = new(42);
    private static MusicKeyboardNative _musicNative = new();

    public static async Task<int> Run()
    {
        (string Name, Func<Task> Run)[] tests =
        [
            ("AutoPickCleanupPreservesLegacyHold_OriginalRegression", Sync(LegacyCleanup)),
            ("FirstMusicSuppressionPreservesActualMusicNativeHold", Sync(FirstSuppression)),
            ("RepeatedMusicSuppressionIsIdempotent", Sync(RepeatedSuppression)),
            ("DisabledPickupSuppressionPreservesActualMusicNativeHold", Sync(DisabledSuppression)),
            ("PickupDisablePreservesMusicHold", Sync(DisablePickup)),
            ("SuppressionReleasesOnlyPickupOwnKey", SuppressionReleasesPickup),
            ("SharedKeyRejectsOtherOwnerAndForeignUpDoesNotInject", Sync(SharedKey)),
            ("QueuedCancelledWorkerCannotRestartAfterUnsuppression", CancelledQueuedWorker),
            ("OldWorkerFinallyCannotReleaseNewMusicOwner", OldWorkerFinally),
            ("OldWorkerCannotClearNewWorkerBusyFlag", OldWorkerBusy),
            ("BackgroundPickupCleanupUsesOriginalRoute", BackgroundRoute),
            ("ForegroundAndBackgroundSameKeyHaveExplicitConflict", ForegroundBackgroundConflict),
            ("SchedulerHoldEndsAtItsOwnDuration", Sync(SchedulerHoldExpiry)),
            ("SchedulerTapRetainsNormalLifecycle", Sync(SchedulerTap)),
            ("SchedulerSafetyReleasePreservesOtherOwner", Sync(SchedulerSafetyRelease)),
            ("EmergencyReleaseCleansAllProgramOwners", Sync(EmergencyRelease)),
            ("PhysicalKeyGuardDefersKeyUpAndRetainsOwnership", Sync(PhysicalProtection)),
            ("PhysicalStateSurvivesVisualClearAndIgnoresInjectedEvents", Sync(PhysicalState)),
            ("GenericModifierHookAliasProtectsHold", Sync(GenericModifierAlias)),
            ("ModifierInjectionSideProtectsOnlyMatchingPhysicalSide", Sync(ModifierSides)),
            ("BackgroundPhysicalKeyStillCompletesOriginalMessagePair", BackgroundPhysicalKey),
            ("EmergencyBackgroundCleanupKeepsRouteDespitePhysicalKey", Sync(EmergencyBackgroundPhysicalKey)),
            ("NativeDownFailureDoesNotCreateOwnership", Sync(DownFailure)),
            ("NativeUpFailureRetainsOwnershipForRetry", UpFailure),
            ("NativeReleaseExceptionRetainsOwnershipForRetry", ReleaseException),
            ("PickupFailedCleanupTokenIsRetried", PickupReleaseRetry),
            ("RetriedPickupKeyUpRestartsCooldownBeforeNextDown", RetryRestartsCooldown),
            ("PartialNativeBatchCommitsOnlySuccessfulPrefix", Sync(PartialBatch)),
            ("OwnershipConflictDoesNotSubmitLaterBatchCommands", Sync(ConflictingBatch)),
            ("SchedulerTracksOnlySuccessfullySubmittedPrefix", Sync(SchedulerPartialBatch)),
            ("EqualOwnerNamesDoNotShareIdentity", Sync(OwnerIdentity)),
            ("FailedBackgroundDownDoesNotCreateOwnership", BackgroundDownFailure),
            ("CustomExecutorCleanupNeverTouchesHardware", CustomExecutorIsolation),
            ("ReleaseAndNewOwnerAcquisitionAreSerialized", ConcurrentHandoff),
            ("ScanIdentityMatchesActualSubmittedScanAndExtended", Sync(ScanIdentityMatrix)),
            ("MemoryScancodeBoundaryIgnoresVkMetadata", Sync(ScancodeBoundary)),
            ("DeferredSchedulerRetainsHoldWithoutExhaustingFailureBudget", Sync(DeferredScheduler)),
            ("DeferredBatchPreservesPrefixAndRecoversUnsubmittedUps", Sync(DeferredBatch)),
            ("DeferredTicketsFenceReplacementAndClosePublicationRaces", DeferredTicket),
            ("DeferredRecoveryFailureRetainsOriginalRouteAndOwner", Sync(DeferredFailureRoute)),
            ("UnobservedPhysicalStateIsNotReportedAsReleased", Sync(UnobservedPhysicalState))
        ];
        int failed = 0, baselineFailed = 0, index = 0;
        foreach (var test in tests)
        {
            Reset();
            try { await test.Run(); Console.WriteLine($"PASS {test.Name}"); }
            catch (Exception error) { failed++; if (index < 34) baselineFailed++; Console.Error.WriteLine($"FAIL {test.Name}: {error}"); }
            finally { Reset(); }
            index++;
        }
        Console.WriteLine($"BASELINE {34 - baselineFailed}/34; P1 {tests.Length - 34 - (failed - baselineFailed)}/{tests.Length - 34}");
        Console.WriteLine($"RESULT {tests.Length - failed}/{tests.Length} passed; {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static Func<Task> Sync(Action action) => () => { action(); return Task.CompletedTask; };
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void Reset()
    {
        // All state below is process-local. No release/Dispose during runner cleanup.
        HardwareInputSimulator.ClearHeldKeys();
        _musicNative = new();
        HardwareInputSimulator.ForegroundGuard = () => true;
        HardwareInputSimulator.PhysicalKeyGuard = (_, _, _) => false;
        HardwareInputSimulator.ObservationProvider = null;
        HardwareInputSimulator.WindowIdentityProvider = handle => new(handle, 1, 1, 1);
        User32.Reset();
    }
    private static (ushort Scan, ushort Vk) Key(string key) =>
        (HardwareInputSimulator.GetScancode(key), HardwareInputSimulator.GetVirtualKey(key));
    private static bool Down(string key, IntPtr target = default)
    {
        var k = Key(key); return User32.IsDown(k.Scan, k.Vk, target);
    }
    private static MusicKeyCommand MusicCommand(string key, bool down) =>
        new(new PerformanceEvent { Key = key, Kind = MusicNoteKind.Hold, DurationMs = 1000 }, down);
    private static void MusicDown(string key)
    {
        Require(_musicNative.Send([MusicCommand(key, true)]).SubmittedCount == 1, "Music Down failed");
        Require(Down(key), "Music Down missing from memory system");
    }
    private static OwnedKeyCommand OwnedCommand(string key, bool down)
    {
        var k = Key(key); return new(k.Scan, k.Vk, down);
    }
    private static void OwnedDown(InputOwner owner, string key) =>
        Require(HardwareInputSimulator.SubmitOwnedBatch(owner, [OwnedCommand(key, true)]).SubmittedCount == 1, "Owner Down failed");
    private static AutoPickTrigger Pickup(bool enabled)
    {
        var config = new MemoryConfig(); config.Config.AutoPick.Enabled = enabled;
        return new(config, null!, null!);
    }
    private static AutoPickInputChannel QueuedChannel(List<Func<Task>> queued, Func<bool>? suppress = null) =>
        new(suppressCheck: suppress, scheduleTask: queued.Add);

    private static void LegacyCleanup()
    {
        var key = Key("A");
        Require(HardwareInputSimulator.SendKey(key.Scan, key.Vk, false), "Legacy setup failed");
        using var channel = new AutoPickInputChannel(); channel.ForceReleaseAll();
        Require(Down("A"), "AutoPick ordinary cleanup released another channel's Hold");
    }
    private static void FirstSuppression()
    {
        MusicDown("A"); using var pickup = Pickup(true);
        int before = User32.Events.Count; pickup.MusicSuppressed = true;
        Require(Down("A") && User32.Events.Count == before, "First suppression emitted a music KeyUp");
        pickup.OnCapture(null!); // Actual early return avoids capture/OCR boundaries.
    }
    private static void RepeatedSuppression()
    {
        MusicDown("A");
        using (var actualPickup = Pickup(true))
        {
            int before = User32.Events.Count;
            for (int i = 0; i < 20; i++) actualPickup.MusicSuppressed = true;
            Require(Down("A") && User32.Events.Count == before, "Repeated actual-channel suppression emitted music input");
        }
        var channel = new CountingChannel(); var config = new MemoryConfig(); config.Config.AutoPick.Enabled = true;
        using var pickup = new AutoPickTrigger(config, null!, null!, inputChannel: channel);
        pickup.MusicSuppressed = true; int afterFirst = channel.Releases;
        for (int i = 0; i < 20; i++) pickup.MusicSuppressed = true;
        Require(channel.Releases == afterFirst, "Repeated suppression performed repeated cleanup");
        Require(Down("A"), "Repeated suppression released music Hold");
    }
    private static void DisabledSuppression()
    {
        MusicDown("A"); using var pickup = Pickup(false); int before = User32.Events.Count;
        pickup.MusicSuppressed = true; pickup.MusicSuppressed = true; pickup.OnCapture(null!);
        pickup.MusicSuppressed = false; pickup.OnCapture(null!);
        Require(Down("A") && User32.Events.Count == before, "Disabled pickup interfered with music");
    }
    private static void DisablePickup()
    {
        MusicDown("A"); using var pickup = Pickup(true); pickup.IsEnabled = false;
        Require(Down("A"), "Disabling pickup released music Hold");
    }
    private static async Task SuppressionReleasesPickup()
    {
        var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued);
        var config = new MemoryConfig(); config.Config.AutoPick.Enabled = true;
        using var pickup = new AutoPickTrigger(config, null!, null!, inputChannel: channel);
        Require(channel.TryTrigger("F", 100, 0, IntPtr.Zero, false), "Pickup trigger rejected");
        var worker = queued.Single()();
        try
        {
            Require(Down("F"), "Pickup F did not go down"); MusicDown("A"); pickup.MusicSuppressed = true;
            Require(!Down("F") && Down("A"), "Suppression failed ownership isolation");
        }
        finally { await worker; }
    }
    private static void SharedKey()
    {
        var pickup = new InputOwner("AutoPick test"); OwnedDown(pickup, "F"); int before = User32.Events.Count;
        Require(_musicNative.Send([MusicCommand("F", true)]).SubmittedCount == 0, "Shared-key Down was not rejected");
        Require(User32.Events.Count == before && Down("F"), "Conflict emitted input or released existing key");
        HardwareInputSimulator.ReleaseOwnedKeys(pickup); MusicDown("F"); before = User32.Events.Count;
        Require(HardwareInputSimulator.SubmitOwnedBatch(pickup, [OwnedCommand("F", false)]).SubmittedCount == 1, "Foreign Up not idempotent");
        Require(Down("F") && User32.Events.Count == before, "Foreign Up released new music owner");
        _musicNative.ReleaseOwnedKeys(); Require(!Down("F"), "Music could not release shared key");
    }
    private static async Task CancelledQueuedWorker()
    {
        bool suppressed = false; var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued, () => suppressed);
        Require(channel.TryTrigger("F", 20, 0, IntPtr.Zero, false), "Pickup trigger rejected");
        suppressed = true; channel.ForceReleaseAll(); MusicDown("F"); suppressed = false;
        int before = User32.Events.Count; await queued.Single()();
        Require(Down("F") && User32.Events.Count == before, "Cancelled queued worker sent late input after unsuppression");
    }
    private static async Task OldWorkerFinally()
    {
        var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued);
        Require(channel.TryTrigger("F", 100, 0, IntPtr.Zero, false), "Pickup trigger rejected"); var worker = queued.Single()();
        try
        {
            Require(Down("F"), "Pickup F did not go down"); channel.ForceReleaseAll(); MusicDown("F");
            int before = User32.Events.Count; await worker;
            Require(Down("F") && User32.Events.Count == before, "Old worker finally released Music F");
        }
        finally { await worker; }
    }
    private static async Task OldWorkerBusy()
    {
        var queued = new List<Func<Task>>();
        var finishOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCurrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var channel = new AutoPickInputChannel(scheduleTask: queued.Add,
            customExecutor: (_, _, _, _) => ++calls == 1 ? finishOld.Task : finishCurrent.Task);
        Require(channel.TryTrigger("F", 20, 0, IntPtr.Zero, false), "First trigger rejected");
        var old = queued.Single()(); Task current = Task.CompletedTask;
        try
        {
            channel.ForceReleaseAll();
            Require(channel.TryTrigger("A", 100, 0, IntPtr.Zero, false), "Second trigger rejected"); current = queued[1]();
            finishOld.SetResult(); await old; Require(channel.IsBusy, "Old worker cleared new worker busy state");
        }
        finally { finishOld.TrySetResult(); finishCurrent.TrySetResult(); await Task.WhenAll(old, current); }
        Require(!channel.IsBusy, "New worker failed to finish cleanly");
    }
    private static async Task BackgroundRoute()
    {
        var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued);
        Require(channel.TryTrigger("F", 100, 0, Target, true), "Background trigger rejected"); var worker = queued.Single()();
        try
        {
            Require(Down("F", Target), "Background Down absent"); MusicDown("A"); channel.ForceReleaseAll();
            Require(!Down("F", Target) && Down("A"), "Background cleanup used wrong owner/route");
            Require(User32.Events.Last(e => e.Vk == Key("F").Vk).Target == Target, "Cleanup lost original target");
        }
        finally { await worker; }
    }
    private static async Task ForegroundBackgroundConflict()
    {
        var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued);
        MusicDown("F"); Require(channel.TryTrigger("F", 20, 0, Target, true), "Background request rejected before arbitration");
        int before = User32.Events.Count; await queued.Single()();
        Require(Down("F") && !Down("F", Target) && User32.Events.Count == before, "Background path bypassed shared-key ownership");
    }
    private static MusicNoteScheduler Scheduler(params PerformanceEvent[] notes)
    {
        var scheduler = new MusicNoteScheduler(new ActualNativeTransport(), monotonicMilliseconds: () => 0);
        scheduler.Load(notes); return scheduler;
    }
    private static PerformanceEvent Note(string key, int duration = 1000, MusicNoteKind kind = MusicNoteKind.Hold) =>
        new() { Key = key, TimeMs = 0, DurationMs = duration, Kind = kind };
    private static void SchedulerHoldExpiry()
    {
        var scheduler = Scheduler(Note("A")); scheduler.Advance(0, true, Target, MusicInputMode.Keyboard);
        using var pickup = Pickup(true); pickup.MusicSuppressed = true;
        scheduler.Advance(999, true, Target, MusicInputMode.Keyboard);
        Require(Down("A") && scheduler.ActiveKeys.SequenceEqual(["A"]), "Hold ended before duration");
        scheduler.Advance(1000, true, Target, MusicInputMode.Keyboard);
        Require(!Down("A") && scheduler.ActiveKeys.Length == 0 && HardwareInputSimulator.GetHeldKeys().Count == 0, "Hold did not end at duration");
    }
    private static void SchedulerTap()
    {
        var scheduler = Scheduler(Note("F", 45, MusicNoteKind.Tap)); scheduler.Advance(0, true, Target, MusicInputMode.Keyboard);
        scheduler.Advance(44, true, Target, MusicInputMode.Keyboard); Require(Down("F"), "Tap ended early");
        scheduler.Advance(45, true, Target, MusicInputMode.Keyboard);
        Require(!Down("F") && scheduler.ActiveKeys.Length == 0 && User32.Events.Count == 2, "Tap lifecycle changed");
    }
    private static void SchedulerSafetyRelease()
    {
        var owner = new InputOwner("Pickup"); OwnedDown(owner, "F");
        var scheduler = Scheduler(Note("A")); scheduler.Advance(0, true, Target, MusicInputMode.Keyboard);
        scheduler.ReleaseAll(Target, MusicInputMode.Keyboard); _musicNative.ReleaseOwnedKeys();
        Require(!Down("A") && Down("F") && scheduler.ActiveKeys.Length == 0, "Music safety release affected another owner");
        scheduler.Seek(500, Target, MusicInputMode.Keyboard); Require(Down("F"), "Seek safety cleanup affected another owner");
    }
    private static void EmergencyRelease()
    {
        OwnedDown(new InputOwner("Pickup"), "F"); MusicDown("A");
        Require(HardwareInputSimulator.ReleaseAllHeldKeys() == 2, "Emergency cleanup omitted owners");
        Require(!Down("A") && !Down("F") && HardwareInputSimulator.GetHeldKeys().Count == 0, "Emergency cleanup left program-held input");
        int before = User32.Events.Count; HardwareInputSimulator.ReleaseAllHeldKeys();
        Require(User32.Events.Count == before, "Emergency cleanup broadcast unowned KeyUp");
    }
    private static void PhysicalProtection()
    {
        MusicDown("F"); var physical = new PhysicalKeyboardState(); physical.Apply(Key("F").Scan, Key("F").Vk, true, false);
        HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
        int before = User32.Events.Count; _musicNative.ReleaseOwnedKeys(); HardwareInputSimulator.ReleaseAllHeldKeys();
        Require(Down("F") && User32.Events.Count == before, "Physical user hold received synthetic KeyUp");
        Require(HardwareInputSimulator.GetHeldKeys().Count == 1, "Physical protection discarded an uncompleted release obligation");
        physical.Apply(Key("F").Scan, Key("F").Vk, false, false); HardwareInputSimulator.ReleaseAllHeldKeys();
        Require(User32.Events.Count == before + 1 && !Down("F") && HardwareInputSimulator.GetHeldKeys().Count == 0,
            "Later cleanup did not complete the original deferred Up");
    }
    private static void PhysicalState()
    {
        var physical = new PhysicalKeyboardState(); var visual = new MusicPhysicalKeys();
        foreach (ushort vk in new ushort[] { 0x46, 0x42, 0x10 }) Require(physical.Apply(vk, true, false), "Physical Down not recorded");
        visual.Apply("F", true, false); visual.Clear();
        Require(physical.IsHeld(0x46) && physical.IsHeld(0x42) && physical.IsHeld(0x10), "Visual clear affected physical state");
        Require(!physical.Apply(0x46, false, true) && physical.IsHeld(0x46), "Injected Up altered physical state");
        Require(!physical.Apply(0x4a, true, true) && !physical.IsHeld(0x4a), "Injected Down altered physical state");
        foreach (ushort vk in new ushort[] { 0x46, 0x42, 0x10 }) Require(physical.Apply(vk, false, false) && !physical.IsHeld(vk), "Physical Up not recorded");
    }
    private static void GenericModifierAlias()
    {
        foreach (var (scan, genericVk, hookVk) in new (ushort, ushort, ushort)[]
                 { (0x2a, 0x10, 0xa0), (0x1d, 0x11, 0xa2), (0x38, 0x12, 0xa4) })
        {
            var owner = new InputOwner("Generic modifier"); var physical = new PhysicalKeyboardState();
            Require(HardwareInputSimulator.SendKey(owner, scan, genericVk, false), "Modifier setup failed");
            physical.Apply(scan, hookVk, true, false);
            Require(physical.IsHeld(genericVk), "Generic VK query ignored side-specific hook state");
            HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
            int before = User32.Events.Count; HardwareInputSimulator.ReleaseOwnedKeys(owner);
            Require(User32.Events.Count == before, $"Generic VK {genericVk:X2} ignored physical hook VK {hookVk:X2} and emitted KeyUp");
            Require(HardwareInputSimulator.HasOwnedKeys(owner), "Protected modifier discarded its release obligation");
            physical.Apply(scan, hookVk, false, false);
            HardwareInputSimulator.ReleaseOwnedKeys(owner);
            Require(!HardwareInputSimulator.HasOwnedKeys(owner), "Modifier obligation did not complete after physical Up");
        }
    }
    private static void ModifierSides()
    {
        (ushort Scan, ushort Vk, ushort PhysicalVk, bool Protect)[] cases =
        [
            (0x2a, 0x10, 0xa0, true), (0x2a, 0x10, 0xa1, false),
            (0x36, 0x10, 0xa1, true), (0x36, 0xa1, 0xa0, false),
            (0x1d, 0xa3, 0xa2, true), (0x1d, 0xa3, 0xa3, false),
            (0x38, 0xa5, 0xa4, true), (0x38, 0xa5, 0xa5, false)
        ];
        foreach (var c in cases)
        {
            Reset();
            var owner = new InputOwner("Modifier side"); var physical = new PhysicalKeyboardState();
            Require(HardwareInputSimulator.SendKey(owner, c.Scan, c.Vk, false), "Modifier Down setup failed");
            ushort physicalScan = c.PhysicalVk switch { 0xa0 => 0x2a, 0xa1 => 0x36, 0xa2 or 0xa3 => 0x1d, _ => 0x38 };
            bool physicalExtended = c.PhysicalVk is 0xa3 or 0xa5;
            physical.Apply(physicalScan, c.PhysicalVk, true, false, physicalExtended);
            HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
            int before = User32.Events.Count; HardwareInputSimulator.ReleaseOwnedKeys(owner);
            int expectedEvents = before + (c.Protect ? 0 : 1);
            Require(User32.Events.Count == expectedEvents,
                $"scan={c.Scan:X2}, VK={c.Vk:X2}, physical={c.PhysicalVk:X2}: incorrect physical-side release decision");
            Require(HardwareInputSimulator.HasOwnedKeys(owner) == c.Protect, "Modifier protection and release obligation diverged");
            if (!c.Protect)
                Require(User32.Events[^1].IsUp, "Opposite physical modifier swallowed injected KeyUp");
            physical.Apply(physicalScan, c.PhysicalVk, false, false, physicalExtended);
            HardwareInputSimulator.ReleaseOwnedKeys(owner);
            Require(!HardwareInputSimulator.HasOwnedKeys(owner), "Modifier obligation did not finish after physical Up");
        }
    }
    private static async Task BackgroundPhysicalKey()
    {
        var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued);
        Require(channel.TryTrigger("F", 100, 0, Target, true), "Background request rejected"); var worker = queued.Single()();
        try
        {
            var physical = new PhysicalKeyboardState(); physical.Apply(0x46, true, false);
            HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
            int nativeCalls = User32.SendCalls; channel.ForceReleaseAll();
            Require(!Down("F", Target), "Physical F swallowed the original window's background WM_KEYUP");
            Require(User32.SendCalls == nativeCalls && User32.Events.Count(e => e.Target == Target && e.IsUp) == 1,
                "Background cleanup injected system input or failed to complete original message pair");
            Require(HardwareInputSimulator.GetHeldKeys().Count == 0, "Background cleanup left stale ownership");
        }
        finally { await worker; }
    }
    private static void EmergencyBackgroundPhysicalKey()
    {
        var owner = new InputOwner("Background emergency");
        Require(HardwareInputSimulator.SendBackgroundKey(owner, Target, "F", false), "Background setup failed");
        var physical = new PhysicalKeyboardState(); physical.Apply(0x46, true, false);
        HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
        int nativeCalls = User32.SendCalls; HardwareInputSimulator.ReleaseAllHeldKeys();
        Require(!Down("F", Target) && User32.SendCalls == nativeCalls, "Emergency background release touched system input or left window key held");
        Require(User32.Events.Count == 2 && User32.Events[^1].IsUp && User32.Events[^1].Target == Target,
            "Emergency cleanup failed to complete original HWND message pair");
        Require(HardwareInputSimulator.GetHeldKeys().Count == 0, "Emergency background cleanup left stale ownership");
    }
    private static void DownFailure()
    {
        User32.NextSubmittedCount = 0;
        Require(_musicNative.Send([MusicCommand("A", true)]).SubmittedCount == 0, "Failed Down reported success");
        Require(!Down("A") && HardwareInputSimulator.GetHeldKeys().Count == 0, "Failed Down created ownership");
    }
    private static async Task UpFailure()
    {
        MusicDown("A"); User32.NextSubmittedCount = 0;
        Require(_musicNative.Send([MusicCommand("A", false)]).SubmittedCount == 0, "Failed Up reported success");
        Require(Down("A") && HardwareInputSimulator.GetHeldKeys().Count == 1, "Failed Up lost ownership");
        await WaitForOwnedRetry();
        _musicNative.ReleaseOwnedKeys();
        Require(!Down("A") && HardwareInputSimulator.GetHeldKeys().Count == 0, "Failed Up could not be retried");
    }
    private static async Task ReleaseException()
    {
        MusicDown("A"); User32.ThrowNextSend = true; _musicNative.ReleaseOwnedKeys();
        Require(Down("A") && HardwareInputSimulator.GetHeldKeys().Count == 1, "Exceptional cleanup lost ownership");
        await WaitForOwnedRetry();
        HardwareInputSimulator.ReleaseAllHeldKeys();
        Require(!Down("A") && HardwareInputSimulator.GetHeldKeys().Count == 0, "Emergency retry lost retained key");
    }
    private static async Task PickupReleaseRetry()
    {
        var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued);
        Require(channel.TryTrigger("F", 20, 0, IntPtr.Zero, false), "Pickup trigger rejected"); var worker = queued.Single()();
        User32.RejectAllSends = true;
        try { await worker; Require(Down("F"), "Failure setup did not retain key"); }
        finally { User32.RejectAllSends = false; await worker; }
        await WaitForOwnedRetry();
        channel.ForceReleaseAll();
        Require(!Down("F") && HardwareInputSimulator.GetHeldKeys().Count == 0, "Completed worker discarded failed-cleanup token");
    }
    private static async Task WaitForOwnedRetry()
    {
        long next = HardwareInputSimulator.GetOwnedKeys().Max(key => key.NextAttemptMs);
        while (next > Environment.TickCount64)
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, next - Environment.TickCount64)));
    }
    private static async Task RetryRestartsCooldown()
    {
        const int cooldownMs = 100;
        var queued = new List<Func<Task>>(); var sender = new ControlledSender();
        using var channel = new AutoPickInputChannel(keySender: sender, scheduleTask: queued.Add);
        Require(channel.TryTrigger("A", 20, cooldownMs, IntPtr.Zero, false), "Warmup request rejected");
        await queued[0]();
        await Task.Delay(cooldownMs + 10);
        Require(channel.IsCooldownReady(cooldownMs), "Old cooldown did not expire");
        sender.AllowRelease = false;
        Require(channel.TryTrigger("F", 20, cooldownMs, IntPtr.Zero, false), "Failure request rejected");
        await queued[1]();
        Require(!channel.IsBusy && sender.HeldCount == 1 && channel.IsCooldownReady(cooldownMs),
            "Failure setup did not retain a pending owner beyond the old cooldown");
        sender.AllowRelease = true; int beforeDowns = sender.DownCount;
        Require(!channel.TryTrigger("F", 20, cooldownMs, IntPtr.Zero, false), "Retry Up allowed a new Down before its new cooldown elapsed");
        Require(sender.HeldCount == 0 && sender.DownCount == beforeDowns && queued.Count == 2,
            "Retry failed to release old owner or queued input during cooldown");
        Require(!channel.IsCooldownReady(cooldownMs), "Retried Up did not restart cooldown");
        await Task.Delay(cooldownMs + 10);
        Require(channel.TryTrigger("F", 20, cooldownMs, IntPtr.Zero, false), "New Down still rejected after retried-Up cooldown");
        await queued[2]();
        Require(sender.DownCount == beforeDowns + 1 && sender.HeldCount == 0, "Post-cooldown lifecycle did not complete");
    }
    private static void PartialBatch()
    {
        User32.NextSubmittedCount = 1;
        var sent = _musicNative.Send([MusicCommand("A", true), MusicCommand("S", true)]);
        Require(sent.SubmittedCount == 1 && Down("A") && !Down("S"), "Native partial prefix mismatch");
        Require(HardwareInputSimulator.GetHeldKeys().Count == 1, "Failed suffix was registered as held");
        _musicNative.ReleaseOwnedKeys(); Require(!Down("A"), "Partial prefix could not be cleaned");
    }
    private static void ConflictingBatch()
    {
        OwnedDown(new InputOwner("Pickup"), "F"); int before = User32.Events.Count;
        var sent = _musicNative.Send([MusicCommand("F", true), MusicCommand("A", true)]);
        Require(sent.SubmittedCount == 0 && User32.Events.Count == before && !Down("A"), "Batch skipped conflict then submitted later command");
    }
    private static void SchedulerPartialBatch()
    {
        User32.NextSubmittedCount = 1; var scheduler = Scheduler(Note("A"), Note("S"));
        scheduler.Advance(0, true, Target, MusicInputMode.Keyboard);
        Require(scheduler.ActiveKeys.SequenceEqual(["A"]) && Down("A") && !Down("S"), "Scheduler/native/ledger prefix ownership diverged");
        scheduler.ReleaseAll(Target, MusicInputMode.Keyboard);
        Require(scheduler.ActiveKeys.Length == 0 && HardwareInputSimulator.GetHeldKeys().Count == 0, "Scheduler partial batch cleanup diverged");
    }
    private static void OwnerIdentity()
    {
        var first = new InputOwner("same name"); var other = new InputOwner("same name"); OwnedDown(first, "F");
        int before = User32.Events.Count; HardwareInputSimulator.ReleaseOwnedKeys(other);
        Require(Down("F") && User32.Events.Count == before, "Owner display name granted release authority");
    }
    private static async Task BackgroundDownFailure()
    {
        var queued = new List<Func<Task>>(); using var channel = QueuedChannel(queued); User32.FailNextPost = true;
        Require(channel.TryTrigger("F", 20, 0, Target, true), "Background request rejected"); await queued.Single()();
        Require(!Down("F", Target) && HardwareInputSimulator.GetHeldKeys().Count == 0 && User32.Events.Count == 0, "Failed background Down created ownership/stray Up");
    }
    private static async Task CustomExecutorIsolation()
    {
        var queued = new List<Func<Task>>(); int calls = 0;
        using var channel = new AutoPickInputChannel(customExecutor: (_, _, _, _) => { calls++; return Task.CompletedTask; }, scheduleTask: queued.Add);
        MusicDown("A"); int before = User32.SendCalls + User32.PostCalls;
        Require(channel.TryTrigger("F", 20, 0, IntPtr.Zero, false), "Custom trigger rejected"); await queued.Single()();
        channel.ForceReleaseAll(); channel.Dispose();
        Require(calls == 1 && Down("A") && User32.SendCalls + User32.PostCalls == before, "Custom executor cleanup reached hardware");
    }
    private static async Task ConcurrentHandoff()
    {
        var registry = new InputOwnershipRegistry(); var old = new InputOwner("old"); var current = new InputOwner("current");
        var events = new List<bool>(); using var entered = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim();
        bool first = true;
        OwnedKeySubmission Sender(IReadOnlyList<OwnedKeyCommand> commands)
        {
            if (first)
            {
                first = false; entered.Set();
                Require(resume.Wait(TimeSpan.FromSeconds(5)), "Memory sender barrier timed out");
            }
            events.AddRange(commands.Select(c => c.IsDown)); return new((uint)commands.Count, 0);
        }
        var down = OwnedCommand("F", true); Func<ushort, ushort, bool> physical = (_, _) => false;
        var acquire = Task.Run(() => registry.Submit(old, [down], Sender, physical));
        try
        {
            Require(entered.Wait(TimeSpan.FromSeconds(5)), "Sender did not reach barrier");
            var release = Task.Run(() => registry.ReleaseOwned(old, physical));
            var next = Task.Run(() => registry.Submit(current, [down], Sender, physical));
            resume.Set(); await Task.WhenAll(acquire, release, next); registry.ReleaseAll(physical);
            bool systemDown = false;
            foreach (bool isDown in events)
            {
                Require(isDown != systemDown, "Serialized ownership emitted duplicate Down or unowned Up"); systemDown = isDown;
            }
            Require(!systemDown && registry.Snapshot().Count == 0, "Serialized release/acquire left state inconsistent");
        }
        finally { resume.Set(); await acquire; }
    }

    private static void ScanIdentityMatrix()
    {
        (ushort PhysicalScan, ushort PhysicalVk, bool PhysicalExtended, bool Protect)[] cases =
        [
            (0x10, 0x41, false, false), // Same VK, different position (layout swap).
            (0x1e, 0x51, false, true),  // Same position, different VK (layout swap).
            (0x1e, 0x41, true, false)   // Same scan, different actual extended flag.
        ];
        foreach (var c in cases)
        {
            Reset();
            var physical = new PhysicalKeyboardState();
            HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
            var owner = new InputOwner("scan matrix");
            OwnedDown(owner, "A");
            physical.Apply(c.PhysicalScan, c.PhysicalVk, true, false, c.PhysicalExtended);
            int before = User32.Events.Count;
            var sent = HardwareInputSimulator.SubmitOwnedBatch(owner, [OwnedCommand("A", false)]);
            Require(sent.DeferredByPhysicalHold == c.Protect && sent.SubmittedCount == (c.Protect ? 0u : 1u),
                "Physical protection did not follow actual scan/extended identity");
            Require(HardwareInputSimulator.HasOwnedKeys(owner) == c.Protect && Down("A") == c.Protect,
                "Protection result, ledger and memory input diverged");
            Require(User32.Events.Count == before + (c.Protect ? 0 : 1), "Wrong native Up decision");
            physical.Apply(c.PhysicalScan, c.PhysicalVk, false, false, c.PhysicalExtended);
            HardwareInputSimulator.CaptureDeferredReleases()?.Invoke();
            Require(!HardwareInputSimulator.HasOwnedKeys(owner) && !Down("A"), "Physical Up did not resolve deferred owner");
        }
        Reset();
        var first = new InputOwner("first"); var second = new InputOwner("second");
        Require(HardwareInputSimulator.SubmitOwnedBatch(first, [new(0x1e, 0x41, true)]).SubmittedCount == 1,
            "First scan Down rejected");
        Require(HardwareInputSimulator.SubmitOwnedBatch(second, [new(0x10, 0x41, true)]).SubmittedCount == 1,
            "Same VK on different scan falsely conflicted");
        Require(HardwareInputSimulator.SubmitOwnedBatch(second, [new(0x1e, 0x51, true)]).SubmittedCount == 0,
            "Same scan with a different VK bypassed owner exclusion");
        HardwareInputSimulator.EmergencyReleaseAllHeldKeys();
        Require(HardwareInputSimulator.GetOwnedKeys().Count == 0, "Scan identity cleanup failed");
    }

    private static void ScancodeBoundary()
    {
        User32.INPUT Input(ushort scan, ushort vk, bool up, bool extended = false) => new()
        {
            type = User32.INPUTTYPE.INPUT_KEYBOARD,
            ki = new() { wScan = scan, wVk = vk, dwFlags = User32.KEYEVENTF.KEYEVENTF_SCANCODE |
                (up ? User32.KEYEVENTF.KEYEVENTF_KEYUP : 0) |
                (extended ? User32.KEYEVENTF.KEYEVENTF_EXTENDEDKEY : 0) }
        };
        User32.SendInput(1, [Input(0x1e, 0x41, false)], 0);
        Require(User32.IsDown(0x1e, 0x51), "Fake still incorrectly includes VK in SCANCODE identity");
        User32.SendInput(1, [Input(0x1e, 0x51, true, true)], 0);
        Require(User32.IsDown(0x1e, 0x41), "Fake ignored extended identity");
        User32.SendInput(1, [Input(0x1e, 0x51, true)], 0);
        Require(!User32.IsDown(0x1e, 0x41), "Same scan/different VK did not release fake input");
        var physical = new PhysicalKeyboardState();
        HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
        var owner = new InputOwner("extended actual submission");
        Require(HardwareInputSimulator.SubmitOwnedBatch(owner, [new(0x1d, 0xa3, true, true)]).SubmittedCount == 1,
            "Extended Down failed");
        Require(User32.Events[^1].Extended && User32.IsDown(0x1d, 0x11, extended: true),
            "Actual native flags lost extended identity");
        physical.Apply(0x1d, 0xa2, true, false); // Left Ctrl must not swallow right Ctrl Up.
        HardwareInputSimulator.ReleaseOwnedKeys(owner);
        Require(User32.Events[^1].IsUp && User32.Events[^1].Extended && !HardwareInputSimulator.HasOwnedKeys(owner),
            "Extended release used VK side rather than native identity");
    }

    private static void DeferredScheduler()
    {
        double now = 0;
        var options = new MusicPlaybackOptions { ReleaseRetryAttempts = 2, ReleaseRetryIntervalMs = 10 };
        var scheduler = new MusicNoteScheduler(new ActualNativeTransport(), options, () => now);
        var physical = new PhysicalKeyboardState(); HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
        scheduler.Load([Note("A", 10)]); int exhausted = 0; scheduler.ReleaseExhausted += _ => exhausted++;
        scheduler.Advance(0, true, Target, MusicInputMode.Keyboard);
        physical.Apply(0x1e, 0x51, true, false);
        scheduler.Advance(10, true, Target, MusicInputMode.Keyboard);
        int before = User32.Events.Count;
        for (int i = 0; i < 8; i++)
        {
            now += 10; scheduler.RetryPendingReleases();
            Require(scheduler.ActiveKeys.SequenceEqual(["A"]) && HardwareInputSimulator.GetOwnedKeys().Single().ReleaseDeferred,
                "Deferred Up deleted scheduler or owner obligation");
        }
        Require(exhausted == 0 && User32.Events.Count == before && !scheduler.HasPendingReleases,
            "Physical hold exhausted failure retries, sent Up, or blocks worker exit");
        physical.Apply(0x1e, 0x51, false, false);
        HardwareInputSimulator.CaptureDeferredReleases()?.Invoke();
        Require(!Down("A") && HardwareInputSimulator.GetOwnedKeys().Count == 0 && scheduler.ActiveKeys.Length == 0,
            "Deferred recovery did not finish and reconcile the original obligation");
        now += 10; scheduler.RetryPendingReleases();
        Require(scheduler.ActiveKeys.Length == 0 && User32.Events.Count == before + 1,
            "Scheduler did not reconcile completed owner, or duplicated Up");
    }

    private static void DeferredBatch()
    {
        var physical = new PhysicalKeyboardState(); HardwareInputSimulator.PhysicalKeyGuard = physical.IsHeld;
        var owner = new InputOwner("batch"); OwnedDown(owner, "A"); OwnedDown(owner, "F");
        physical.Apply(0x1e, 0x51, true, false);
        int before = User32.Events.Count;
        var submission = HardwareInputSimulator.SubmitOwnedBatch(owner,
            [OwnedCommand("A", false), OwnedCommand("F", false), OwnedCommand("S", true)]);
        Require(submission.SubmittedCount == 0 && submission.DeferredByPhysicalHold && User32.Events.Count == before,
            "Deferred prefix submitted later commands or reported success");
        Require(HardwareInputSimulator.GetOwnedKeys().Count == 2 &&
            HardwareInputSimulator.GetOwnedKeys().All(key => key.ReleaseDeferred) && !Down("S"),
            "Unsubmitted suffix lost release recovery or created a new owner");
        physical.Apply(0x1e, 0x51, false, false);
        HardwareInputSimulator.CaptureDeferredReleases()?.Invoke();
        Require(!Down("A") && !Down("F") && !Down("S") && HardwareInputSimulator.GetOwnedKeys().Count == 0,
            "Deferred suffix did not recover only its requested original Ups");
    }

    private static async Task DeferredTicket()
    {
        var registry = new InputOwnershipRegistry(); var owner = new InputOwner("reused owner");
        bool physical = true; int ups = 0;
        OwnedKeySubmission Sender(IReadOnlyList<OwnedKeyCommand> commands)
        {
            ups += commands.Count(command => !command.IsDown); return new((uint)commands.Count, 0);
        }
        bool Guard(ushort scan, ushort vk, bool extended) => physical;
        var down = OwnedCommand("A", true); var up = OwnedCommand("A", false);
        registry.Submit(owner, [down], Sender, Guard); registry.Submit(owner, [up], Sender, Guard);
        var oldTicket = registry.CaptureDeferredReleases(Guard); Require(oldTicket != null, "Missing deferred ticket");
        physical = false; registry.ReleaseOwned(owner, Guard);
        registry.Submit(owner, [down], Sender, Guard); physical = true; registry.Submit(owner, [up], Sender, Guard);
        physical = false; oldTicket!();
        Require(registry.Snapshot().Count == 1 && ups == 1, "Old deferred callback released replacement lease");
        registry.CaptureDeferredReleases(Guard)?.Invoke();
        Require(registry.Snapshot().Count == 0 && ups == 2, "Current deferred ticket failed to release its own lease");

        // Deterministic first-publication race: the physical Up happens inside the
        // guard, before the first deferred snapshot exists. No desktop Hook runs.
        var firstRace = new InputOwnershipRegistry();
        bool heldAtFirstCheck = true;
        int recoveryAttempts = 0;
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OwnedKeySubmission RaceSender(IReadOnlyList<OwnedKeyCommand> commands)
        {
            if (commands.Any(command => !command.IsDown))
            {
                if (Interlocked.Increment(ref recoveryAttempts) == 1) return new(0, 5);
                recovered.TrySetResult();
            }
            return new((uint)commands.Count, 0);
        }
        bool FirstRaceGuard(ushort scan, ushort vk, bool extended)
        {
            if (!heldAtFirstCheck) return false;
            heldAtFirstCheck = false;
            Require(firstRace.CaptureDeferredReleases(FirstRaceGuard) == null, "Race did not precede first publication");
            return true; // A previously sampled physical Down, immediately followed by Up.
        }
        firstRace.Submit(owner, [down], RaceSender, FirstRaceGuard);
        var delayed = firstRace.Submit(owner, [up], RaceSender, FirstRaceGuard);
        Require(delayed.DeferredByPhysicalHold && delayed.SubmittedCount == 0, "Race changed prefix acknowledgement");
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Require(firstRace.Snapshot().Count == 0, "Physical Up before publication stranded original release");
        Require(recoveryAttempts == 2, "Missed-event catch-up did not use the remaining bounded native budget");

        // A queued ticket sees a new physical Down and must re-arm without an empty
        // snapshot window in which the next physical Up could lose its wakeup.
        var rearm = new InputOwnershipRegistry(); bool rearmHeld = true, triggerRace = false;
        Action? upDuringGuard = null;
        bool RearmGuard(ushort scan, ushort vk, bool extended)
        {
            if (!triggerRace) return rearmHeld;
            triggerRace = false; rearmHeld = false;
            upDuringGuard = rearm.CaptureDeferredReleases(RearmGuard);
            return true;
        }
        rearm.Submit(owner, [down], Sender, RearmGuard); rearm.Submit(owner, [up], Sender, RearmGuard);
        var rearmTicket = rearm.CaptureDeferredReleases(RearmGuard);
        triggerRace = true; rearmTicket!();
        Require(upDuringGuard != null && rearm.Snapshot().Single().ReleaseDeferred,
            "Re-armed ticket hid original deferred lease from the next physical Up");
        upDuringGuard!(); Require(rearm.Snapshot().Count == 0, "Re-armed physical Up did not complete original release");

        // Capture on the Hook-facing path must return even while a native sender
        // holds the registry gate. Only execution of a captured ticket takes it.
        var locked = new InputOwnershipRegistry();
        locked.Submit(owner, [down], Sender, Guard);
        physical = true; locked.Submit(owner, [up], Sender, Guard);
        using var entered = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim();
        OwnedKeySubmission BlockingSender(IReadOnlyList<OwnedKeyCommand> commands)
        {
            entered.Set(); Require(resume.Wait(TimeSpan.FromSeconds(3)), "Memory sender barrier timed out");
            return new((uint)commands.Count, 0);
        }
        var inNative = Task.Run(() => locked.Submit(new InputOwner("other key"), [OwnedCommand("F", true)], BlockingSender, Guard));
        Task<Action?>? capture = null;
        try
        {
            Require(entered.Wait(TimeSpan.FromSeconds(3)), "Sender did not enter registry gate");
            capture = Task.Run(() => locked.CaptureDeferredReleases(Guard));
            Require(await Task.WhenAny(capture, Task.Delay(1000)) == capture && await capture != null,
                "Hook-facing capture waited on the native submission lock");
        }
        finally { resume.Set(); await inNative; if (capture != null) await capture; }
    }

    private static void DeferredFailureRoute()
    {
        long now = 0;
        var registry = new InputOwnershipRegistry(() => now); var owner = new InputOwner("original route");
        bool physical = true, fail = false; int originalUps = 0, wrongRouteCalls = 0;
        OwnedKeySubmission Original(IReadOnlyList<OwnedKeyCommand> commands)
        {
            if (fail) return new(0, 5);
            originalUps += commands.Count(command => !command.IsDown); return new((uint)commands.Count, 0);
        }
        OwnedKeySubmission Wrong(IReadOnlyList<OwnedKeyCommand> commands)
        { wrongRouteCalls++; return new((uint)commands.Count, 0); }
        bool Guard(ushort scan, ushort vk, bool extended) => physical;
        registry.Submit(owner, [new(0x1d, 0xa3, true, true)], Original, Guard);
        var delayed = registry.Submit(owner, [new(0x1d, 0x11, false, true)], Wrong, Guard);
        Require(delayed.SubmittedCount == 0 && delayed.DeferredByPhysicalHold, "Protected Up reported completed");
        physical = false; fail = true; registry.CaptureDeferredReleases(Guard)?.Invoke();
        var held = registry.Snapshot().Single();
        Require(ReferenceEquals(held.Owner, owner) && held.Scancode == 0x1d && held.Extended && !held.ReleaseDeferred &&
            originalUps == 0 && wrongRouteCalls == 0, "Failed recovery lost owner, identity or original route");
        Require(registry.CaptureDeferredReleases(Guard) == null, "Native failure remained on unbounded physical-event recovery path");
        fail = false;
        Require(registry.ReleaseOwned(owner, Guard) == 0, "Ordinary cleanup bypassed the shared retry interval");
        now = held.NextAttemptMs;
        registry.ReleaseOwned(owner, Guard);
        Require(registry.Snapshot().Count == 0 && originalUps == 1 && wrongRouteCalls == 0,
            "Recovery did not complete the original sender's Up");
    }

    private static void UnobservedPhysicalState()
    {
        var physical = new PhysicalKeyboardState();
        Require(physical.GetObservation(0x1e, 0x41) == PhysicalKeyObservation.ObservingNoDownSeen,
            "Never observed state was labelled released");
        Require(!physical.Apply(0x1e, 0x41, true, true) &&
            physical.GetObservation(0x1e, 0x41) == PhysicalKeyObservation.ObservingNoDownSeen,
            "Injected event became physical evidence");
        physical.Apply(0x1e, 0x51, false, false);
        Require(physical.GetObservation(0x1e, 0x41) == PhysicalKeyObservation.ObservedReleased,
            "Observed physical Up ignored because VK differs");
        MusicDown("A"); HardwareInputSimulator.PhysicalKeyGuard = null;
        var result = _musicNative.Send([MusicCommand("A", false)]);
        Require(result.SubmittedCount == 0 && result.DeferredByPhysicalHold && Down("A") &&
            HardwareInputSimulator.GetOwnedKeys().Single().ReleaseDeferred, "Unavailable observation discarded release obligation");
    }

    private sealed class MemoryConfig : IConfigService { public AppConfig Config { get; } = new(); }
    private sealed class CountingChannel : IAutoPickInputChannel
    {
        public int Releases { get; private set; }
        public bool IsBusy => false;
        public long LastKeyUpTimestamp => 0;
        public bool IsCooldownReady(int cooldownMs) => true;
        public bool TryTrigger(string keyName, int holdDurationMs, int cooldownMs, IntPtr hwnd, bool runInBackground) => throw new InvalidOperationException("Counting-only channel must not send input.");
        public void ForceReleaseAll() => Releases++;
        public void Dispose() { }
    }
    private sealed class ControlledSender : IAutoPickKeySender
    {
        // A programmable boundary for channel timing only. No arbitration or native
        // behavior is implemented here; those are exercised through real Hardware above.
        private readonly HashSet<InputOwner> _held = [];
        public bool AllowRelease { get; set; } = true;
        public int DownCount { get; private set; }
        public int HeldCount => _held.Count;
        public bool Down(InputOwner owner, string keyName, IntPtr hwnd, bool runInBackground)
        {
            DownCount++; _held.Add(owner); return true;
        }
        public bool Up(InputOwner owner, string keyName, IntPtr hwnd, bool runInBackground) => ReleaseOwned(owner);
        public bool ReleaseOwned(InputOwner owner)
        {
            if (_held.Contains(owner) && !AllowRelease) return false;
            _held.Remove(owner); return true;
        }
    }
    private sealed class ActualNativeTransport : IMusicInputTransport
    {
        private readonly MusicKeyboardNative _native = new();
        public IReadOnlyList<MusicInputResult> Submit(IReadOnlyList<MusicKeyCommand> commands, IntPtr target, MusicInputMode mode)
        {
            var sent = _native.Send(commands);
            return commands.Select((command, i) => new MusicInputResult(command, i < sent.SubmittedCount,
                i < sent.SubmittedCount ? null : $"Memory-native rejection: {sent.ErrorCode}",
                i >= sent.SubmittedCount && sent.DeferredByPhysicalHold,
                sent.Receipts?.ElementAtOrDefault(i))).ToArray();
        }
        public InputLeaseReceipt? GetReceipt(long leaseId) => _native.GetReceipt(leaseId);
        public void AcknowledgeReceipt(long leaseId) => _native.AcknowledgeReceipt(leaseId);
        public void RestartRelease(long leaseId) => _native.RestartRelease(leaseId);
        public void ConfigureReleasePolicy(MusicPlaybackOptions options) => _native.ConfigureReleasePolicy(options);
        public void FreezeAdmission() => _native.FreezeAdmission();
    }
}
