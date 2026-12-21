using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.HotkeyCapture;
using Vanara.PInvoke;
using Xunit;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class OwnedInputSessionTest
{
    internal sealed class FakeTransport : INativeInputTransport
    {
        public List<OwnedKeyCommand[]> KeyBatches { get; } = [];
        public List<OwnedKeyCommand[]> ButtonBatches { get; } = [];
        public List<(int Dx, int Dy, int Detents)> Motions { get; } = [];
        public Point Cursor { get; set; }
        public Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission>? KeyHandler { get; set; }
        public Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission>? ButtonHandler { get; set; }
        public bool FailPosition { get; set; }
        public Point? ForcedCursorAfterPosition { get; set; }

        public InputPhysicalObservation Observe(OwnedKeyCommand command, long epoch) =>
            new(1, true, InputPhysicalState.Released);

        public OwnedKeySubmission SendKeys(IReadOnlyList<OwnedKeyCommand> commands)
        {
            var arr = commands.ToArray();
            KeyBatches.Add(arr);
            return KeyHandler is not null ? KeyHandler(arr) : new OwnedKeySubmission((uint)arr.Length, 0);
        }

        public OwnedKeySubmission SendButtons(IReadOnlyList<OwnedKeyCommand> commands)
        {
            var arr = commands.ToArray();
            ButtonBatches.Add(arr);
            return ButtonHandler is not null ? ButtonHandler(arr) : new OwnedKeySubmission((uint)arr.Length, 0);
        }

        public OwnedKeySubmission SendMotion(int dx, int dy, int detents)
        {
            Motions.Add((dx, dy, detents));
            return new OwnedKeySubmission(1, 0);
        }

        public bool Position(Point screen)
        {
            if (FailPosition) return false;
            Cursor = ForcedCursorAfterPosition ?? screen;
            return true;
        }

        public Point ReadCursor() => Cursor;
    }

    private sealed class FakeHotkeyHook : IHotkeyHook
    {
        public event EventHandler<KeyPressedEventArgs>? KeyPressed;
        public List<(User32.HotKeyModifiers Mod, Keys Key)> Registered { get; } = [];
        public bool FailF12 { get; set; }

        public void RegisterHotKey(User32.HotKeyModifiers modifier, Keys key)
        {
            if (FailF12 && key == Keys.F12) throw new InvalidOperationException("F12 busy");
            Registered.Add((modifier, key));
        }
        public void UnregisterHotKey() => Registered.Clear();
        public HotkeyUnregisterResult UnregisterHotKey(User32.HotKeyModifiers modifier, Keys key) =>
            Registered.Remove((modifier, key)) ? HotkeyUnregisterResult.Unregistered : HotkeyUnregisterResult.NotRegistered;
        public void Trigger(User32.HotKeyModifiers modifier, Keys key) => KeyPressed?.Invoke(this, new KeyPressedEventArgs(modifier, key));
        public void Dispose() => Registered.Clear();
    }

    private sealed class StubConfigService : IConfigService
    {
        public AppConfig Config { get; } = new();
        public void Save() { }
        public Task SaveAsync() => Task.CompletedTask;
        public void Reload() { }
    }

    internal static (OwnedInputSession Session, FakeTransport Transport, InputOwnershipRegistry Registry, EmergencyStop Stop) CreateSession(
        Func<Guid, InputWindowIdentity, NormalizedViewport, InputMode, InputGuardCheck>? guard = null,
        FakeTransport? transport = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        long now = 1000;
        var reg = new InputOwnershipRegistry(() => now);
        var stop = new EmergencyStop();
        stop.SetRegistered(true);
        var tr = transport ?? new FakeTransport();
        var vp = new NormalizedViewport(0, 0, 2560, 1440, 144, 1);
        var win = new InputWindowIdentity(new IntPtr(0x1234), 42, 7, 999);
        var opts = new InputSessionOptions(
            Guid.NewGuid(),
            win,
            vp,
            ScreenMetricProfile.Cn2K,
            reg,
            tr,
            stop,
            guard ?? ((_, _, _, _) => new InputGuardCheck(true)),
            MonotonicMs: () => now,
            DelayAsync: delay ?? ((d, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                now += Math.Max(1, (long)d.TotalMilliseconds);
                return Task.CompletedTask;
            }),
            ReleaseAttempts: 3,
            ReleaseIntervalMs: 5);
        return (new OwnedInputSession(opts), tr, reg, stop);
    }

    [Fact]
    public async Task DualKeyPress_SubmitsSingleDownBatch_AndReverseUpBatch()
    {
        var (session, transport, _, _) = CreateSession();
        await using (session)
        {
            await using (await session.PressAsync(KeyMask.W | KeyMask.D, CancellationToken.None))
            {
                Assert.Equal(2, session.OwnedKeysCount);
                Assert.Single(transport.KeyBatches);
                Assert.Equal(new[] { (ushort)0x11, (ushort)0x20 }, transport.KeyBatches[0].Select(c => c.Scancode).ToArray());
                Assert.All(transport.KeyBatches[0], c => Assert.True(c.IsDown));
            }

            Assert.Equal(0, session.OwnedKeysCount);
            Assert.Equal(0, session.OwnedButtonsCount);
            Assert.Equal(0, session.InFlightCount);
            Assert.Equal(2, transport.KeyBatches.Count);
            // Reverse order on Up: D then W in a single batch.
            Assert.Equal(new[] { (ushort)0x20, (ushort)0x11 }, transport.KeyBatches[1].Select(c => c.Scancode).ToArray());
            Assert.All(transport.KeyBatches[1], c => Assert.False(c.IsDown));
        }
        Assert.False(session.ReleaseFault);
    }

    [Fact]
    public async Task ShortSubmitOnDualKey_CompensatesSubmittedPrefixOnly()
    {
        var transport = new FakeTransport();
        transport.KeyHandler = cmds => cmds[0].IsDown ? new OwnedKeySubmission(1, 5) : new OwnedKeySubmission((uint)cmds.Count, 0);
        var (session, _, _, _) = CreateSession(transport: transport);

        await using (session)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.PressAsync(KeyMask.W | KeyMask.D, CancellationToken.None).AsTask());
            Assert.Equal(0, session.OwnedKeysCount);
            Assert.Equal(2, transport.KeyBatches.Count);
            // Compensating release only lifts W (the single submitted prefix key).
            Assert.Single(transport.KeyBatches[1]);
            Assert.Equal((ushort)0x11, transport.KeyBatches[1][0].Scancode);
            Assert.False(transport.KeyBatches[1][0].IsDown);
        }
        Assert.False(session.ReleaseFault);
    }

    [Fact]
    public async Task CancelDuringHold_ReleasesKeysWithIndependentCleanupToken()
    {
        using var cts = new CancellationTokenSource();
        var holdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (session, transport, _, _) = CreateSession(delay: async (d, ct) =>
        {
            holdEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });

        await using (session)
        {
            var holdTask = session.HoldAsync(KeyMask.W | KeyMask.Shift, TimeSpan.FromSeconds(5), cts.Token);
            await holdEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, session.OwnedKeysCount);

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => holdTask);
            Assert.Equal(0, session.OwnedKeysCount);
            Assert.Equal(0, session.InFlightCount);
            Assert.Equal(2, transport.KeyBatches.Count);
            Assert.All(transport.KeyBatches[1], c => Assert.False(c.IsDown));
        }
    }

    [Fact]
    public async Task FocusLossGuard_ClosesAdmissionAndDrainsHeldKeys()
    {
        bool focused = true;
        var (session, _, _, _) = CreateSession(guard: (_, _, _, _) => new InputGuardCheck(focused, focused ? null : "FocusLost"));

        await using (session)
        {
            var lease = await session.PressAsync(KeyMask.W, CancellationToken.None);
            Assert.Equal(1, session.OwnedKeysCount);

            focused = false;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.MoveRelativeAsync(0.01, 0, CancellationToken.None));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(0, session.OwnedKeysCount);
            Assert.True(session.IsStopped);
            await lease.DisposeAsync();
        }
        Assert.False(session.ReleaseFault);
    }

    [Fact]
    public async Task ClickAsync_RejectsCursorMismatch_AndPairsButtonUpOnCancel()
    {
        var transport = new FakeTransport { ForcedCursorAfterPosition = new Point(1280, 720) };
        var (session, _, _, _) = CreateSession(transport: transport);

        await using (session)
        {
            // Target (0.20, 0.50) -> x=512, cursor read back at 1280 -> exceeds 0.003 tolerance.
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClickAsync(new Uv(0.20, 0.50), CancellationToken.None));
            Assert.Empty(transport.ButtonBatches);
            Assert.Equal(0, session.OwnedButtonsCount);
        }

        using var cts = new CancellationTokenSource();
        var t2 = new FakeTransport();
        var (session2, _, _, _) = CreateSession(transport: t2, delay: (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });

        await using (session2)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session2.ClickAsync(new Uv(0.50, 0.50), cts.Token));
            Assert.Equal(2, t2.ButtonBatches.Count);
            Assert.True(t2.ButtonBatches[0][0].IsDown);
            Assert.False(t2.ButtonBatches[1][0].IsDown);
            Assert.Equal(0, session2.OwnedButtonsCount);
        }
    }

    [Fact]
    public async Task ReleaseFailure_SetsReleaseFault_WithoutFakeClearing_AndLocksEmergencyStop()
    {
        var transport = new FakeTransport();
        transport.KeyHandler = cmds => cmds[0].IsDown ? new OwnedKeySubmission((uint)cmds.Count, 0) : new OwnedKeySubmission(0, 5);
        var (session, _, reg, stop) = CreateSession(transport: transport);

        await session.PressAsync(KeyMask.W, CancellationToken.None);
        await session.ReleaseAsync();

        Assert.True(session.ReleaseFault);
        Assert.Equal(1, session.OwnedKeysCount);
        Assert.NotEmpty(reg.CapturePublishedSnapshot().Leases);

        // EmergencyStop remains locked in ReleaseFault so no new session can start.
        var ex = Assert.Throws<InvalidOperationException>(() => CreateSessionWithExistingStop(stop, new InputOwnershipRegistry()));
        Assert.Equal("ReleaseFault", ex.Message);
    }

    [Fact]
    public async Task DesktopHotkeysKeepMusicAndAutoPickAlongsideNavigationStop()
    {
        var config = new StubConfigService();
        var hook = new FakeHotkeyHook();
        var stop = new EmergencyStop();
        using var hotkeys = new HotkeyService(config, hookFactory: () => hook, emergencyStop: stop);
        hotkeys.Initialize(includeConfiguredHotkeys: true);
        Assert.True(stop.IsReady);
        Assert.Contains((User32.HotKeyModifiers.MOD_NONE, Keys.F8), hook.Registered);
        Assert.Contains((User32.HotKeyModifiers.MOD_NONE, Keys.F9), hook.Registered);
        Assert.DoesNotContain((User32.HotKeyModifiers.MOD_NONE, Keys.F12), hook.Registered);
        Assert.True(hotkeys.ApplyHotkeys(new HotkeyConfig { ToggleMusicHotkey = "F7" }).Success);
        Assert.Contains((User32.HotKeyModifiers.MOD_NONE, Keys.F7), hook.Registered);
        Assert.True(stop.IsReady);
        hotkeys.RequestStop(Environment.TickCount64 + 2000);
        await hotkeys.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(stop.IsReady);
    }

    [Fact]
    public async Task HotkeyService_WithEmergencyStop_RegistersOnlyF12_AndNeverFreezesGlobalAdmission()
    {
        var config = new StubConfigService();
        config.Config.Hotkey.ToggleAutoPickHotkey = "F8";
        var hook = new FakeHotkeyHook();
        var stop = new EmergencyStop();
        using var hotkeys = new HotkeyService(config, hookFactory: () => hook, emergencyStop: stop);

        hotkeys.Initialize();
        Assert.True(stop.IsReady);
        Assert.Single(hook.Registered);
        Assert.Equal((User32.HotKeyModifiers.MOD_NONE, Keys.F12), hook.Registered[0]);
        // Legacy HotkeyConfig stays readable and untouched.
        Assert.Equal("F8", config.Config.Hotkey.ToggleAutoPickHotkey);

        // Even after ApplyHotkeys, only F12 remains registered.
        var apply = hotkeys.ApplyHotkeys(new HotkeyConfig { ToggleAutoPickHotkey = "F7", ToggleMusicHotkey = "F9" });
        Assert.True(apply.Success);
        Assert.Single(hook.Registered);
        Assert.Equal((User32.HotKeyModifiers.MOD_NONE, Keys.F12), hook.Registered[0]);

        long now = 100;
        var reg = new InputOwnershipRegistry(() => now);
        var session = CreateSessionWithExistingStop(stop, reg, () => now);
        await session.PressAsync(KeyMask.W, CancellationToken.None);

        // Press global F12: drains session, NEVER permanently freezes registry admission.
        hook.Trigger(User32.HotKeyModifiers.MOD_NONE, Keys.F12);
        await stop.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(reg.IsClosing);
        Assert.Equal(0, session.OwnedKeysCount);
        Assert.False(session.ReleaseFault);

        // A new session can attach cleanly right after F12 stop.
        await using var next = CreateSessionWithExistingStop(stop, reg, () => now);
        Assert.False(next.IsStopped);
    }

    private static OwnedInputSession CreateSessionWithExistingStop(EmergencyStop stop, InputOwnershipRegistry reg, Func<long>? clock = null)
    {
        var vp = new NormalizedViewport(0, 0, 2560, 1440, 144, 1);
        var win = new InputWindowIdentity(new IntPtr(0x1234), 42, 7, 999);
        return new OwnedInputSession(new InputSessionOptions(
            Guid.NewGuid(), win, vp, ScreenMetricProfile.Cn2K, reg, new FakeTransport(), stop,
            (_, _, _, _) => new InputGuardCheck(true),
            MonotonicMs: clock ?? (() => 100),
            DelayAsync: (_, _) => Task.CompletedTask));
    }
}
