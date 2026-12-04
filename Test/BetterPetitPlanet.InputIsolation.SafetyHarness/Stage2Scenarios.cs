using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoPick;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.GameTask.Music.Service;
using Vanara.PInvoke;

internal static class Stage2Scenarios
{
    private static readonly IntPtr Target = new(42);
    public static async Task<int> Run()
    {
        (string Name, Func<Task> Run)[] groups =
        [
            ("ExhaustedLeaseCompletionReconcilesSchedulerAndLoad", ExhaustionAndLoad),
            ("OldLeaseReceiptCannotReleaseReplacement", OldLease),
            ("HookFaultRecoveryKeepsOldEpochUnknown", HookEpoch),
            ("HookCallbackNeverWaitsForBusinessSubscriber", HookLock),
            ("OriginalWindowIdentityAndMouseObligations", WindowAndMouse),
            ("ShutdownDeadlineAndPersistenceFailureRemainVisible", ShutdownEvidence),
            ("RapidSameKeyPauseStopRestartKeepsReceiptsConsistent", RepeatedLifecycle),
            ("ClosingPublishesBlockedNativeAndRejectsLatePickup", ClosingInFlight)
        ];
        int failed = 0;
        foreach (var group in groups)
        {
            Reset();
            try { await group.Run(); Console.WriteLine("PASS STAGE2 " + group.Name); }
            catch (Exception ex) { failed++; Console.Error.WriteLine("FAIL STAGE2 " + group.Name + ": " + ex); }
            finally { Reset(); }
        }
        Console.WriteLine($"STAGE2 {groups.Length - failed}/{groups.Length} groups passed; {failed} failed");
        return failed == 0 ? 0 : 1;
    }
    private static void Reset()
    {
        HardwareInputSimulator.ClearHeldKeys();
        HardwareInputSimulator.ForegroundGuard = () => true;
        HardwareInputSimulator.PhysicalKeyGuard = (_, _, _) => false;
        HardwareInputSimulator.ObservationProvider = null;
        HardwareInputSimulator.WindowIdentityProvider = handle => new(handle, 1, 1, 1);
        User32.Reset();
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
    private static PerformanceEvent Note(string key = "A", int duration = 10000) =>
        new() { Key = key, DurationMs = duration, Kind = MusicNoteKind.Hold };
    private static async Task Until(Func<bool> condition)
    {
        long limit = Environment.TickCount64 + 1500;
        while (!condition() && Environment.TickCount64 < limit) await Task.Delay(2);
        Check(condition(), "Bounded memory condition did not complete");
    }
    private static async Task ExhaustionAndLoad()
    {
        var config = new MemoryConfig();
        var options = new MusicPlaybackOptions { ReleaseRetryAttempts = 2, ReleaseRetryIntervalMs = 2 };
        var transport = new ReceiptTransport(options);
        var service = new MusicPlaybackService(config, null!, null!, inputTransport: transport, options: options);
        try
        {
            service.ConfigurePreparation(0);
            service.LoadTimeline(new() { Events = [Note()], TotalDurationMs = 10000 });
            service.Play();
            Check(User32.IsDown(0x1e, 0x41), "Service did not submit its in-memory Hold");
            User32.RejectAllSends = true;
            service.Pause();
            await Until(() => HardwareInputSimulator.GetOwnedKeys().Any(k => k.Status == InputLeaseStatus.ExhaustedUnresolved));
            var lease = HardwareInputSimulator.GetOwnedKeys().Single();
            int attempts = User32.SendCalls;
            transport.Native.ReleaseOwnedKeys();
            Check(User32.SendCalls == attempts, "Ordinary cleanup bypassed exhausted native budget");
            User32.RejectAllSends = false;
            transport.Native.RestartRelease(lease.LeaseId);
            Check(transport.Native.ReleaseOwnedKeys() == 1, "Explicit finite recovery did not finish original lease");
            var replacement = new PerformanceTimeline { Events = [Note("F")], TotalDurationMs = 10000 };
            service.LoadTimeline(replacement);
            Check(ReferenceEquals(service.CurrentTimeline, replacement) && service.CaptureSnapshot().ActiveKeys.Length == 0,
                "Confirmed prior release permanently blocked LoadTimeline");
        }
        finally { User32.RejectAllSends = false; await service.ShutdownAsync(Environment.TickCount64 + 300); }

        // A finished pickup has no playback worker to take over native failures.
        // Its physical-Up recovery must consume the same finite lease budget.
        var pickup = new InputOwner("retired physical pickup"); bool held = false;
        HardwareInputSimulator.ConfigureReleasePolicy(pickup, 3, 1);
        HardwareInputSimulator.PhysicalKeyGuard = (_, _, _) => held;
        Check(HardwareInputSimulator.SubmitOwnedBatch(pickup, [new(0x21, 0x46, true)]).SubmittedCount == 1,
            "Retired pickup setup failed");
        held = true; HardwareInputSimulator.ReleaseOwnedKeys(pickup); HardwareInputSimulator.RetireOwner(pickup);
        held = false; User32.NextSubmittedCount = 0;
        int beforeRecovery = User32.SendCalls;
        await HardwareInputSimulator.RecoverDeferredReleasesAsync(Environment.TickCount64 + 150);
        Check(!HardwareInputSimulator.HasOwnedKeys(pickup) && User32.SendCalls == beforeRecovery + 2,
            "Retired pickup's first failed recovery was not taken over by its finite budget");
    }
    private static Task OldLease()
    {
        var registry = new InputOwnershipRegistry(); var owner = new InputOwner("same task owner"); int ups = 0;
        OwnedKeySubmission Sender(IReadOnlyList<OwnedKeyCommand> commands)
        { ups += commands.Count(c => !c.IsDown); return new((uint)commands.Count, 0); }
        bool Guard(ushort scan, ushort vk, bool ext) => false;
        var first = registry.Submit(owner, [new(0x1e, 0x41, true)], Sender, Guard).Receipts!.Single();
        registry.Submit(owner, [new(0x1e, 0x41, false, LeaseId: first.LeaseId)], Sender, Guard);
        var current = registry.Submit(owner, [new(0x1e, 0x51, true)], Sender, Guard).Receipts!.Single();
        Check(first.LeaseId != current.LeaseId, "LeaseId was reused");
        registry.Submit(owner, [new(0x1e, 0x41, false, LeaseId: first.LeaseId)], Sender, Guard);
        Check(ups == 1 && registry.Snapshot().Single().LeaseId == current.LeaseId,
            "Old lease Up released replacement under the same owner");
        registry.AcknowledgeReceipt(owner, first.LeaseId);
        registry.Submit(owner, [new(0x1e, 0x41, false, LeaseId: first.LeaseId)], Sender, Guard);
        Check(ups == 1 && registry.Snapshot().Single().LeaseId == current.LeaseId,
            "Acknowledged old lease fell back to releasing by key");
        return Task.CompletedTask;
    }
    private static async Task HookEpoch()
    {
        HardwareInputSimulator.PhysicalKeyGuard = null;
        HardwareInputSimulator.ObservationProvider = null;
        Check(HardwareInputSimulator.SubmitOwnedBatch(new("startup gap"), [new(0x1e, 0x41, true)]).SubmittedCount == 0,
            "Startup without an observation provider admitted foreground Down");
        var native = new MemoryHook(); var observer = new MusicInputObserver(native);
        observer.ObservationFailed += _ => throw new InvalidOperationException("Memory subscriber failure");
        observer.Start();
        long oldEpoch = observer.HealthSnapshot.ObservationEpoch;
        var oldCallback = native.Callbacks.Single();
        native.Emit(0x100, new(0x41, 0x1e, 0, 0));
        Check(observer.GetInputObservation(0x1e, 0x41, false, oldEpoch).State == InputPhysicalState.Held, "Physical Down lost");
        native.ThrowRead = true;
        native.Emit(0x101, default);
        Check(!observer.GetInputObservation(0x1e, 0x41, false, oldEpoch).Available && native.NextCalls >= 2,
            "Hook failure allowed new Down or skipped CallNext");
        native.ThrowRead = false;
        await observer.RecoverAsync(Environment.TickCount64 + 500);
        Check(observer.HealthSnapshot.IsObserving && observer.HealthSnapshot.ObservationEpoch != oldEpoch,
            "Finite fake Hook recovery did not establish a new epoch");
        Check(observer.GetInputObservation(0x1e, 0x41, false, oldEpoch).State == InputPhysicalState.Unknown,
            "New empty observation table discharged old unknown debt");
        native.Sample = new(0x41, 0x1e, 0, 0); oldCallback(0, new IntPtr(0x101), new IntPtr(1));
        Check(observer.GetInputObservation(0x1e, 0x41, false, oldEpoch).State == InputPhysicalState.Unknown,
            "Retired incarnation modified new physical state");
        native.Emit(0x101, new(0x51, 0x1e, 0, 0));
        Check(observer.GetInputObservation(0x1e, 0x41, false, oldEpoch).State == InputPhysicalState.Released,
            "Matching restored physical Up did not make original debt eligible");
        native.FailUninstall = true;
        var stop = await observer.ShutdownAsync(Environment.TickCount64 + 200);
        Check(stop.Health == ObservationHealth.UnhookFailed && native.UninstallCalls >= 3,
            "Failed native unhook was falsely reported complete");
    }
    private static async Task HookLock()
    {
        var native = new MemoryHook(); var observer = new MusicInputObserver(native);
        using var entered = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim();
        observer.CanObserve = () => { entered.Set(); Check(resume.Wait(3000), "Memory subscriber barrier timed out"); return true; };
        observer.Start();
        try
        {
            Check(entered.Wait(1500), "Asynchronous business dispatcher did not start");
            var callback = Task.Run(() => native.Emit(0x100, new(0x41, 0x1e, 0, 0)));
            Check(await Task.WhenAny(callback, Task.Delay(300)) == callback,
                "Hook callback synchronously waited for a business subscriber");
            Check(observer.GetInputObservation(0x1e, 0x41, false, observer.HealthSnapshot.ObservationEpoch).State == InputPhysicalState.Held,
                "Blocked business notification prevented physical sampling");
            await callback;
        }
        finally { resume.Set(); await observer.ShutdownAsync(Environment.TickCount64 + 500); }
    }
    private static Task WindowAndMouse()
    {
        var owner = new InputOwner("original window");
        var identity = new InputWindowIdentity(Target, 5, 6, 7);
        HardwareInputSimulator.WindowIdentityProvider = _ => identity;
        Check(HardwareInputSimulator.SendBackgroundKey(owner, Target, "F", false), "Background Down failed");
        int posts = User32.PostCalls;
        identity = identity with { ProcessStartTicks = 8 };
        HardwareInputSimulator.ReleaseOwnedKeys(owner);
        Check(User32.PostCalls == posts && HardwareInputSimulator.GetOwnedKeys().Single().Status is
            InputLeaseStatus.TargetGoneUnresolved or InputLeaseStatus.RouteUnknown,
            "Old background Up was sent to a changed window identity");
        var invalidLease = HardwareInputSimulator.GetOwnedKeys().Single();
        identity = identity with { ProcessStartTicks = 7 };
        HardwareInputSimulator.RestartRelease(owner, invalidLease.LeaseId);
        HardwareInputSimulator.ReleaseOwnedKeys(owner);
        Check(User32.PostCalls == posts && HardwareInputSimulator.GetOwnedKeys().Single().Status == invalidLease.Status,
            "Explicit restart forgot an already-known invalid route when its identity appeared to match again");
        Check(HardwareInputSimulator.SubmitOwnedBatch(owner, [new(0x20, 0x44, true)]).SubmittedCount == 1,
            "Deferred suffix setup failed");
        var otherLease = HardwareInputSimulator.GetOwnedKeys().Single(k => k.Scancode == 0x20);
        HardwareInputSimulator.PhysicalKeyGuard = (_, _, _) => true;
        HardwareInputSimulator.SubmitOwnedBatch(owner,
            [new(0x20, 0x44, false, LeaseId: otherLease.LeaseId),
             new(invalidLease.Scancode, invalidLease.Vk, false, LeaseId: invalidLease.LeaseId)]);
        Check(HardwareInputSimulator.GetOwnedKeys().Single(k => k.LeaseId == invalidLease.LeaseId).Status == invalidLease.Status,
            "Another key's physical deferral overwrote permanent invalid-route evidence");
        HardwareInputSimulator.PhysicalKeyGuard = (_, _, _) => false;
        HardwareInputSimulator.RestartRelease(owner, invalidLease.LeaseId);
        HardwareInputSimulator.ReleaseOwnedKeys(owner);
        Check(User32.PostCalls == posts && HardwareInputSimulator.GetOwnedKeys().Single().LeaseId == invalidLease.LeaseId,
            "Deferred suffix revived a known invalid original window route");
        Reset();
        var transport = new KeyInputTransports();
        var result = transport.Submit([new(Note(), true)], Target, MusicInputMode.Mouse).Single();
        Check(result.Submitted && result.Receipt != null && User32.IsMouseDown(Target) &&
            HardwareInputSimulator.GetOwnedKeys().Single().Device == "mouse", "Mouse ownership absent from global audit");
        HardwareInputSimulator.EmergencyReleaseAllHeldKeys();
        Check(!User32.IsMouseDown(Target) && HardwareInputSimulator.GetOwnedKeys().Count == 0,
            "Global cleanup omitted its original mouse route");
        return Task.CompletedTask;
    }
    private static async Task ShutdownEvidence()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new MemoryWriter { Fail = true };
        int requested = 0, observerStops = 0;
        var coordinator = new InputShutdownCoordinator(
            [new("stuck-memory-worker", _ => Interlocked.Increment(ref requested), () => never.Task)],
            () => new { Status = "InFlightUnknown" }, () => new { State = "closing" }, () => new { State = "tracking" },
            _ => Task.CompletedTask, _ => { Interlocked.Increment(ref observerStops); return Task.CompletedTask; }, writer);
        long deadline = Environment.TickCount64 + 140;
        var first = coordinator.Begin(deadline, "memory shutdown");
        Check(ReferenceEquals(first, coordinator.Begin(deadline + 1000, "duplicate")) && requested == 1,
            "Shutdown re-entry restarted requests or extended its deadline");
        var report = await first.WaitAsync(TimeSpan.FromSeconds(2));
        Check(report.PersistenceStatus.Contains("PersistenceFailed") && report.Errors.Any(e => e.Contains("PersistenceFailed")) &&
            report.Participants.Any(p => !p.Completed) && observerStops == 1 && !never.Task.IsCompleted,
            "Deadline/write failure was hidden or timed-out worker was presented as terminated");
        var actualInput = new InputRegistrySnapshot(true, 1, deadline,
            [new(new InputOwner("json"), 0x1e, 0x41, Route: new("postmessage", new(Target, 1, 2, 3)))], [], []);
        using var memory = new MemoryStream();
        await JsonSerializer.SerializeAsync(memory, report with { Input = actualInput }, ShutdownReportWriter.CreateJsonOptions());
        Check(memory.Length > 100, "Actual report serialization did not handle window pointer identity");
    }
    private static async Task RepeatedLifecycle()
    {
        var transport = new ReceiptTransport(new());
        var scheduler = new MusicNoteScheduler(transport);
        long previousLease = 0;
        for (int i = 0; i < 8; i++)
        {
            scheduler.Load([Note(duration: 20)]); scheduler.Advance(0, true, Target, MusicInputMode.Keyboard);
            var lease = HardwareInputSimulator.GetOwnedKeys().Single().LeaseId;
            Check(lease > previousLease, "Repeated same-key task reused a lease"); previousLease = lease;
            scheduler.ReleaseAll(Target, MusicInputMode.Keyboard, restartExhausted: true);
            Check(scheduler.ActiveKeys.Length == 0 && HardwareInputSimulator.GetOwnedKeys().Count == 0,
                "Stop/restart left a completed lease blocking the next same key");
        }
        var config = new MemoryConfig(); var service = new MusicPlaybackService(config, null!, null!, inputTransport: transport);
        service.ConfigurePreparation(0); service.LoadTimeline(new() { Events = [Note()], TotalDurationMs = 10000 });
        try
        {
            service.Play(); service.Pause(); service.Play(); service.Stop();
            Check(service.CaptureSnapshot().ActiveKeys.Length == 0 && HardwareInputSimulator.GetOwnedKeys().Count == 0,
                "Public Pause/Resume/Stop failed its receipt lifecycle");
        }
        finally { await service.ShutdownAsync(Environment.TickCount64 + 300); }
    }
    private static async Task ClosingInFlight()
    {
        var registry = new InputOwnershipRegistry(); var owner = new InputOwner("inflight");
        using var entered = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim(); int calls = 0;
        OwnedKeySubmission Sender(IReadOnlyList<OwnedKeyCommand> commands)
        { Interlocked.Increment(ref calls); entered.Set(); Check(resume.Wait(3000), "Memory native barrier timeout"); return new((uint)commands.Count, 0); }
        var down = Task.Run(() => registry.Submit(owner, [new(0x1e, 0x41, true)], Sender, (_, _, _) => false));
        try
        {
            Check(entered.Wait(1500), "Native memory sender did not enter");
            long deadline = Environment.TickCount64 + 30; registry.FreezeAdmission(deadline);
            var snapshot = registry.CapturePublishedSnapshot();
            Check(snapshot.Closing && snapshot.InFlight.Single().LeaseId != 0,
                "Freeze/snapshot waited for native or omitted admitted in-flight Down");
            await Task.Delay(40);
        }
        finally { resume.Set(); await down; }
        var lease = registry.Snapshot().Single();
        registry.Submit(owner, [new(0x1e, 0x41, false, LeaseId: lease.LeaseId)], Sender, (_, _, _) => false);
        registry.Submit(new("late"), [new(0x21, 0x46, true)], Sender, (_, _, _) => false);
        Check(calls == 1 && registry.Snapshot().Single().Status == InputLeaseStatus.DeadlineExceededUnresolved,
            "Late Down or post-deadline native Up started, or obligation was deleted");
        var queue = new List<Func<Task>>(); using var pickup = new AutoPickInputChannel(scheduleTask: queue.Add);
        Check(pickup.TryTrigger("F", 20, 0, IntPtr.Zero, false), "Pickup setup failed");

        // Exercise the actual playback closing path while its native sender owns
        // both the playback lock and Registry gate. Deadline return is not completion.
        var config = new MemoryConfig(); var transport = new ReceiptTransport(new());
        var service = new MusicPlaybackService(config, null!, null!, inputTransport: transport);
        service.ConfigurePreparation(0); service.LoadTimeline(new() { Events = [Note()], TotalDurationMs = 10000 });
        using var playbackEntered = new ManualResetEventSlim(); using var playbackResume = new ManualResetEventSlim();
        User32.BeforeSend = () => { playbackEntered.Set(); Check(playbackResume.Wait(3000), "Playback native barrier timeout"); };
        var play = Task.Run(service.Play);
        try
        {
            Check(playbackEntered.Wait(1500), "Actual playback did not enter memory native sender");
            long deadline = Environment.TickCount64 + 40;
            pickup.RequestStop(deadline);
            HardwareInputSimulator.FreezeAdmission(deadline); // Permanent; this is the final group.
            await service.ShutdownAsync(deadline).WaitAsync(TimeSpan.FromSeconds(1));
            Check(!service.Completion.IsCompleted && HardwareInputSimulator.CapturePublishedSnapshot().InFlight.Count == 1,
                "A timed-out playback/native wait was reported as actual completion");
        }
        finally { playbackResume.Set(); await play; User32.BeforeSend = null; }
        await service.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        var late = HardwareInputSimulator.CapturePublishedSnapshot().Leases.Single();
        Check(late.LeaseId > 0 && late.DownSubmittedMs > 0 && late.Status == InputLeaseStatus.DeadlineExceededUnresolved,
            "Late admitted Down lacked exact submission evidence or lost its overdue release obligation");
        int before = User32.SendCalls; await queue.Single()();
        Check(!pickup.TryTrigger("A", 20, 0, IntPtr.Zero, false) && User32.SendCalls == before,
            "A pre-closing queued task or new capture task submitted Down after shutdown");
    }
    private sealed class MemoryConfig : IConfigService { public AppConfig Config { get; } = new(); }
    private sealed class ReceiptTransport : IMusicInputTransport
    {
        public MusicKeyboardNative Native { get; } = new(new InputOwner("isolated memory music"));
        public ReceiptTransport(MusicPlaybackOptions options) => Native.ConfigureReleasePolicy(options);
        public IReadOnlyList<MusicInputResult> Submit(IReadOnlyList<MusicKeyCommand> commands, IntPtr target, MusicInputMode mode)
        {
            var result = Native.Send(commands);
            return commands.Select((command, index) => new MusicInputResult(command, index < result.SubmittedCount,
                index < result.SubmittedCount ? null : "Memory native rejection", result.DeferredByPhysicalHold,
                result.Receipts?.ElementAtOrDefault(index))).ToArray();
        }
        public InputLeaseReceipt? GetReceipt(long leaseId) => Native.GetReceipt(leaseId);
        public void AcknowledgeReceipt(long leaseId) => Native.AcknowledgeReceipt(leaseId);
        public void RestartRelease(long leaseId) => Native.RestartRelease(leaseId);
        public void ConfigureReleasePolicy(MusicPlaybackOptions options) => Native.ConfigureReleasePolicy(options);
        public void FreezeAdmission() => Native.FreezeAdmission();
    }
    private sealed class MemoryHook : IMusicInputHookNative
    {
        public List<MusicKeyboardHookCallback> Callbacks { get; } = [];
        public MusicKeyboardHookData Sample;
        public bool ThrowRead, FailUninstall;
        public int NextCalls, UninstallCalls;
        public IntPtr Install(MusicKeyboardHookCallback callback) { Callbacks.Add(callback); return new(Callbacks.Count); }
        public bool Uninstall(IntPtr hook) { Interlocked.Increment(ref UninstallCalls); return !FailUninstall; }
        public MusicKeyboardHookData ReadKeyboardData(IntPtr data) => ThrowRead ? throw new InvalidOperationException("Memory hook read failure") : Sample;
        public IntPtr CallNext(IntPtr hook, int code, IntPtr message, IntPtr data) { Interlocked.Increment(ref NextCalls); return IntPtr.Zero; }
        public void Emit(int message, MusicKeyboardHookData sample) { Sample = sample; Callbacks[^1](0, new(message), new(1)); }
    }
    private sealed class MemoryWriter : IShutdownReportWriter
    {
        public bool Fail;
        public Task WriteAsync(ShutdownReport report, long deadlineMs) => Fail
            ? Task.FromException(new IOException("Configured memory-only persistence failure")) : Task.CompletedTask;
    }
}
