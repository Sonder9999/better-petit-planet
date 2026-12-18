using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask;

public readonly record struct KeyIdentity(ushort Scancode, ushort Vk, bool Extended = false)
{
    public bool Equals(KeyIdentity other) => Scancode != 0 || other.Scancode != 0
        ? Scancode != 0 && Scancode == other.Scancode && Extended == other.Extended
        : Vk == other.Vk;

    public override int GetHashCode() => Scancode != 0
        ? HashCode.Combine(Scancode, Extended)
        : HashCode.Combine((ushort)0, Vk);

    public static KeyIdentity Normalize(ushort scancode, ushort vk, bool extended = false)
    {
        if (scancode == 0 && vk != 0)
        {
            scancode = (ushort)(User32.MapVirtualKey(vk, User32.MAPVK.MAPVK_VK_TO_VSC) & 0xFF);
        }
        else if (scancode != 0 && vk == 0)
        {
            vk = (ushort)(User32.MapVirtualKey(scancode, User32.MAPVK.MAPVK_VSC_TO_VK) & 0xFFFF);
        }
        // The SCANCODE injection uses the caller's actual EXTENDEDKEY flag. A VK
        // label (which can change with layouts) must not select another identity.
        return new KeyIdentity(scancode, vk, extended);
    }
}

public static class HardwareInputSimulator
{
    public static nuint MusicInputMarker => 0x4250504D;
    internal static nuint AutomationInputMarker => 0x42505046; // Preserve the existing dwExtraInfo signature.
    private static ILogger? _logger;

    /// <summary>
    /// 全局前台焦点硬守护委托：当且仅当返回 true 时才允许执行 SendInput 模拟按键按下，杜绝字符泄漏至本程序或其他应用
    /// </summary>
    public static Func<bool>? ForegroundGuard { get; set; }

    /// <summary>
    /// Returns true to defer an injected Up (observed physical hold or unavailable observation).
    /// </summary>
    public static Func<ushort, ushort, bool, bool>? PhysicalKeyGuard { get; set; }
    public static Func<ushort, ushort, bool, long, InputPhysicalObservation>? ObservationProvider { get; set; }
    public static Func<IntPtr, InputWindowIdentity?> WindowIdentityProvider { get; set; } = CaptureWindowIdentity;

    public static InputOwner MusicOwner { get; } = new("MusicPlayback");
    public static InputOwner LegacyOwner { get; } = new("Legacy");
    private static readonly InputOwnershipRegistry Ownership = new();
    internal static InputOwnershipRegistry Registry => Ownership;
    public static bool IsClosing => Ownership.IsClosing;
    public static InputRegistrySnapshot CapturePublishedSnapshot() => Ownership.CapturePublishedSnapshot();
    public static void FreezeAdmission(long deadlineMs) => Ownership.FreezeAdmission(deadlineMs);
    public static InputLeaseReceipt? GetReceipt(InputOwner owner, long leaseId) => Ownership.GetReceipt(owner, leaseId);
    public static void AcknowledgeReceipt(InputOwner owner, long leaseId) => Ownership.AcknowledgeReceipt(owner, leaseId);
    public static void RestartRelease(InputOwner owner, long leaseId) => Ownership.RestartRelease(owner, leaseId);
    public static void RetireOwner(InputOwner owner) => Ownership.RetireOwner(owner);
    public static void ConfigureReleasePolicy(InputOwner owner, int attempts, int intervalMs) => Ownership.ConfigureReleasePolicy(owner, attempts, intervalMs);
    public static Task RequestReleaseAll(long deadlineMs) => Task.Run(async () =>
    {
        while (Environment.TickCount64 < deadlineMs)
        {
            Ownership.ReleaseAll(IsUserPhysicallyHolding, ObservePhysical, deadlineMs);
            var leases = Ownership.Snapshot();
            if (!leases.Any(k => k.Status is InputLeaseStatus.Held or InputLeaseStatus.Failed or InputLeaseStatus.RetryWaiting)) break;
            await Task.Delay((int)Math.Min(10, Math.Max(1, deadlineMs - Environment.TickCount64))).ConfigureAwait(false);
        }
    });
    public static Task RecoverDeferredReleasesAsync(long deadlineMs)
    {
        var pending = Ownership.Snapshot().Where(k => k.ReleaseDeferred).ToArray();
        return Ownership.RecoverLeasesAsync(pending, IsUserPhysicallyHolding, ObservePhysical, deadlineMs);
    }

    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeIsWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint NativeWindowProcess(IntPtr hwnd, out uint processId);
    private static InputWindowIdentity? CaptureWindowIdentity(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !NativeIsWindow(hwnd)) return null;
            uint thread = NativeWindowProcess(hwnd, out uint pid);
            if (thread == 0 || pid == 0) return null;
            using var process = Process.GetProcessById((int)pid);
            return new(hwnd, pid, thread, process.StartTime.ToUniversalTime().Ticks);
        }
        catch { return null; }
    }
    public static InputWindowIdentity? GetWindowIdentity(IntPtr hwnd)
    {
        try
        {
            var identity = WindowIdentityProvider(hwnd);
            return identity is { ProcessId: > 0, ThreadId: > 0, ProcessStartTicks: > 0 } && identity.Handle == hwnd && hwnd != IntPtr.Zero
                ? identity : null;
        }
        catch { return null; }
    }
    public static bool IsOriginalWindow(InputWindowIdentity? identity) => identity != null && GetWindowIdentity(identity.Handle) == identity;

    public static void Initialize(ILogger logger)
    {
        _logger = logger;
    }

    public static bool IsKeyHeld(ushort scancode, ushort vk, bool extended = false)
    {
        var key = KeyIdentity.Normalize(scancode, vk, extended);
        return Ownership.IsHeld(key.Scancode, key.Vk, extended: key.Extended);
    }

    public static bool HasOwnedKeys(InputOwner owner) => Ownership.Snapshot().Any(key => ReferenceEquals(key.Owner, owner));
    public static IReadOnlyList<OwnedKeySnapshot> GetOwnedKeys() => Ownership.Snapshot();

    public static void RecordKeyDown(ushort scancode, ushort vk, bool extended = false)
    {
        if (scancode == 0 && vk == 0) return;
        var key = KeyIdentity.Normalize(scancode, vk, extended);
        Ownership.Record(LegacyOwner, key.Scancode, key.Vk, true, SendNativeBatch, key.Extended);
    }

    public static void RecordKeyUp(ushort scancode, ushort vk, bool extended = false)
    {
        if (scancode == 0 && vk == 0) return;
        var key = KeyIdentity.Normalize(scancode, vk, extended);
        Ownership.Record(LegacyOwner, key.Scancode, key.Vk, false, SendNativeBatch, key.Extended);
    }

    public static IReadOnlyCollection<KeyIdentity> GetHeldKeys() =>
        Ownership.Snapshot().Select(key => new KeyIdentity(key.Scancode, key.Vk, key.Extended)).ToArray();

    // Compatibility bookkeeping only. Runtime cleanup must release, never clear the ledger.
    public static void ClearHeldKeys() => Ownership.Clear();

    public static bool IsUserPhysicallyHolding(ushort scancode, ushort vk, bool extended = false)
    {
        // GetAsyncKeyState also includes our injected Down; it cannot prove a physical
        // press. The observer's non-injected event state is the physical authority.
        // No hook/guard is unavailable observation, so retain the release obligation.
        return PhysicalKeyGuard?.Invoke(scancode, vk, extended) ?? true;
    }
    internal static InputPhysicalObservation ObservePhysical(ushort scan, ushort vk, bool extended, long epoch)
    {
        if (ObservationProvider != null) return ObservationProvider(scan, vk, extended, epoch);
        // Compatibility-only epoch zero; production installs the observer's epoch-aware provider.
        if (PhysicalKeyGuard != null) return new(0, true, PhysicalKeyGuard(scan, vk, extended) ? InputPhysicalState.Held : InputPhysicalState.NoDownSeen);
        return new(0, false, InputPhysicalState.Unknown);
    }

    public static Action? CaptureDeferredReleases()
    {
        var pending = Ownership.Snapshot().Where(k => k.ReleaseDeferred).ToArray();
        var ticket = Ownership.CaptureDeferredReleases(IsUserPhysicallyHolding, ObservePhysical);
        if (ticket == null) return null;
        return () =>
        {
            ticket();
            _ = Ownership.RecoverLeasesAsync(pending, IsUserPhysicallyHolding, ObservePhysical, Environment.TickCount64 + 2000, initialAttempt: false);
        };
    }

    private static readonly Dictionary<string, ushort> ScancodeTable = new(StringComparer.OrdinalIgnoreCase)
    {
        { "A", 0x1E },
        { "B", 0x30 },
        { "C", 0x2E },
        { "D", 0x20 },
        { "E", 0x12 },
        { "F", 0x21 },
        { "G", 0x22 },
        { "H", 0x23 },
        { "I", 0x17 },
        { "J", 0x24 },
        { "K", 0x25 },
        { "L", 0x26 },
        { "M", 0x32 },
        { "N", 0x31 },
        { "O", 0x18 },
        { "P", 0x19 },
        { "Q", 0x10 },
        { "R", 0x13 },
        { "S", 0x1F },
        { "T", 0x14 },
        { "U", 0x16 },
        { "V", 0x2F },
        { "W", 0x11 },
        { "X", 0x2D },
        { "Y", 0x15 },
        { "Z", 0x2C },
        { "SPACE", 0x39 },
        { "空格", 0x39 },
        { "ESC", 0x01 },
        { "ENTER", 0x1C },
        { "回车", 0x1C },
        { "TAB", 0x0F },
        { "SHIFT", 0x2A },
        { "LSHIFT", 0x2A },
        { "CTRL", 0x1D },
        { "LCTRL", 0x1D },
        { "1", 0x02 },
        { "2", 0x03 },
        { "3", 0x04 },
        { "4", 0x05 },
        { "5", 0x06 },
        { "6", 0x07 },
        { "7", 0x08 },
        { "8", 0x09 },
        { "9", 0x0A },
        { "0", 0x0B },
        { "F1", 0x3B },
        { "F2", 0x3C },
        { "F3", 0x3D },
        { "F4", 0x3E },
        { "F5", 0x3F },
        { "F6", 0x40 },
        { "F7", 0x41 },
        { "F8", 0x42 },
        { "F9", 0x43 },
        { "F10", 0x44 },
        { "F11", 0x57 },
        { "F12", 0x58 },
    };

    public static ushort GetScancode(string keyName)
    {
        var trimmed = keyName.Trim();
        if (ScancodeTable.TryGetValue(trimmed, out var scancode))
        {
            return scancode;
        }

        if (Enum.TryParse<User32.VK>("VK_" + trimmed.ToUpperInvariant(), true, out var vk))
        {
            return (ushort)(User32.MapVirtualKey((uint)vk, User32.MAPVK.MAPVK_VK_TO_VSC) & 0xFF);
        }

        return 0;
    }

    public static ushort GetVirtualKey(string keyName)
    {
        var trimmed = keyName.Trim();
        if (string.Equals(trimmed, "SPACE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "空格", StringComparison.OrdinalIgnoreCase))
        {
            return (ushort)User32.VK.VK_SPACE;
        }
        if (string.Equals(trimmed, "ENTER", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "回车", StringComparison.OrdinalIgnoreCase))
        {
            return (ushort)User32.VK.VK_RETURN;
        }
        if (string.Equals(trimmed, "ESC", StringComparison.OrdinalIgnoreCase))
        {
            return (ushort)User32.VK.VK_ESCAPE;
        }
        if (string.Equals(trimmed, "TAB", StringComparison.OrdinalIgnoreCase))
        {
            return (ushort)User32.VK.VK_TAB;
        }
        if (string.Equals(trimmed, "SHIFT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "LSHIFT", StringComparison.OrdinalIgnoreCase))
        {
            return (ushort)User32.VK.VK_LSHIFT;
        }
        if (string.Equals(trimmed, "CTRL", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "LCTRL", StringComparison.OrdinalIgnoreCase))
        {
            return (ushort)User32.VK.VK_LCONTROL;
        }

        if (Enum.TryParse<User32.VK>("VK_" + trimmed.ToUpperInvariant(), true, out var vk))
        {
            return (ushort)vk;
        }

        if (trimmed.Length == 1)
        {
            char c = char.ToUpperInvariant(trimmed[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                return (ushort)c;
            }
        }

        return 0;
    }

    public static bool SendKeyDown(string keyName)
    {
        var scancode = GetScancode(keyName);
        var vk = GetVirtualKey(keyName);
        if (scancode == 0 && vk == 0) return false;
        return SendKey(scancode, vk, isKeyUp: false);
    }

    public static bool SendKeyUp(string keyName)
    {
        var scancode = GetScancode(keyName);
        var vk = GetVirtualKey(keyName);
        if (scancode == 0 && vk == 0) return false;
        return SendKey(scancode, vk, isKeyUp: true);
    }

    public static bool SendScancode(ushort scancode, bool isKeyUp, bool extended = false)
    {
        return SendKey(scancode, 0, isKeyUp, extended);
    }

    public static bool SendKey(ushort scancode, ushort vk, bool isKeyUp, bool extended = false) =>
        SendKey(LegacyOwner, scancode, vk, isKeyUp, extended);

    public static bool SendKey(InputOwner owner, ushort scancode, ushort vk, bool isKeyUp, bool extended = false)
    {
        var key = KeyIdentity.Normalize(scancode, vk, extended);
        var result = SubmitOwnedBatch(owner, new[] { new OwnedKeyCommand(key.Scancode, key.Vk, !isKeyUp, key.Extended) });
        if (isKeyUp && result.SubmittedCount == 1 && result.Receipts?.FirstOrDefault() is { Completed: true } receipt)
            Ownership.AcknowledgeReceipt(owner, receipt.LeaseId);
        return result.SubmittedCount == 1;
    }

    public static OwnedKeySubmission SubmitOwnedBatch(InputOwner owner, IReadOnlyList<OwnedKeyCommand> commands)
    {
        var normalized = commands.Select(command =>
        {
            var key = KeyIdentity.Normalize(command.Scancode, command.Vk, command.Extended);
            return command with { Scancode = key.Scancode, Vk = key.Vk, Extended = key.Extended };
        }).ToArray();
        var submission = Ownership.Submit(owner, normalized, SendNativeBatch, IsUserPhysicallyHolding,
            route: new("foreground-sendinput"), observationProvider: ObservePhysical);
        if (submission.SubmittedCount < normalized.Length)
            _logger?.LogWarning("输入提交未完成: owner={Owner}, submitted={Submitted}/{Count}, error={Error}",
                owner, submission.SubmittedCount, normalized.Length, submission.ErrorCode);
        return submission;
    }

    internal static OwnedKeySubmission SubmitRoutedBatch(InputOwner owner, IReadOnlyList<OwnedKeyCommand> commands,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender, InputRoute route) =>
        Ownership.Submit(owner, commands, sender, IsUserPhysicallyHolding, false, route, ObservePhysical);

    internal static OwnedKeySubmission SubmitOwnedBatch(InputOwnershipRegistry registry, InputOwner owner,
        IReadOnlyList<OwnedKeyCommand> commands, Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender,
        InputRoute route, Func<ushort, ushort, bool, long, InputPhysicalObservation> observe) =>
        registry.Submit(owner, commands, sender, IsUserPhysicallyHolding, route: route, observationProvider: observe);

    private enum DownRejection { Closing = -1, ForegroundLost = -2, ObserverUnavailable = -3, PhysicallyHeld = -4, PhysicalStateUnknown = -5 }

    internal static OwnedKeySubmission SendNativeBatch(IReadOnlyList<OwnedKeyCommand> commands) =>
        SendNativeBatch(commands, ObservePhysical);

    internal static OwnedKeySubmission SendNativeBatch(IReadOnlyList<OwnedKeyCommand> commands,
        Func<ushort, ushort, bool, long, InputPhysicalObservation> observePhysical,
        Func<User32.INPUT[], uint>? sendInput = null)
    {
        // Guard immediately before the native call, including legacy and music batches.
        // Reject only the suffix starting at the first forbidden Down, preserving prefix counts.
        DownRejection rejection = 0;
        int allowed = 0;
        for (; allowed < commands.Count; allowed++)
        {
            var key = commands[allowed];
            if (!key.IsDown) continue;
            rejection = IsClosing ? DownRejection.Closing : ForegroundGuard?.Invoke() == false ? DownRejection.ForegroundLost
                : observePhysical(key.Scancode, key.Vk, key.Extended, 0) switch
                {
                    { Available: false } => DownRejection.ObserverUnavailable,
                    { State: InputPhysicalState.Held } => DownRejection.PhysicallyHeld,
                    { State: InputPhysicalState.Released or InputPhysicalState.NoDownSeen } => 0,
                    _ => DownRejection.PhysicalStateUnknown
                };
            if (rejection == 0) continue;
            Serilog.Log.Warning("Keyboard Down rejected: {Reason} ({Code}), scan={Scan}, vk={Vk}", rejection, (int)rejection, key.Scancode, key.Vk);
            break;
        }
        if (allowed == 0) return new(0, (int)rejection);
        var inputs = commands.Take(allowed).Select(command => new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_KEYBOARD,
            ki = new User32.KEYBDINPUT
            {
                wVk = command.Vk,
                wScan = command.Scancode,
                dwFlags = (command.Scancode != 0 ? User32.KEYEVENTF.KEYEVENTF_SCANCODE : 0) |
                    (command.Extended ? User32.KEYEVENTF.KEYEVENTF_EXTENDEDKEY : 0) |
                    (command.IsDown ? 0 : User32.KEYEVENTF.KEYEVENTF_KEYUP),
                time = 0,
                dwExtraInfo = (IntPtr)MusicInputMarker
            }
        }).ToArray();
        uint sent = sendInput?.Invoke(inputs) ?? User32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<User32.INPUT>());
        if (sent == allowed) return new(sent, (int)rejection);
        int error = Marshal.GetLastWin32Error();
        Serilog.Log.Warning("Keyboard SendInput incomplete: {Sent}/{Allowed}, Win32Error={Error}", sent, allowed, error);
        return new(sent, error);
    }

    public static bool SendBackgroundKey(InputOwner owner, IntPtr hwnd, string keyName, bool isKeyUp)
    {
        if (hwnd == IntPtr.Zero) return false;
        var key = KeyIdentity.Normalize(GetScancode(keyName), GetVirtualKey(keyName));
        var identity = GetWindowIdentity(hwnd);
        if (identity == null) return false;
        OwnedKeySubmission Sender(IReadOnlyList<OwnedKeyCommand> commands)
        {
            uint sent = 0;
            foreach (var command in commands)
            {
                if (!IsOriginalWindow(identity)) return new(sent, 1400);
                if (command.IsDown && IsClosing) return new(sent, 5);
                var lParam = (IntPtr)(1 | (command.Scancode << 16) | (command.Extended ? 1 << 24 : 0) |
                    (command.IsDown ? 0 : (1 << 30) | (1 << 31)));
                if (!User32.PostMessage(new HWND(hwnd), command.IsDown
                        ? User32.WindowMessage.WM_KEYDOWN : User32.WindowMessage.WM_KEYUP,
                        (IntPtr)command.Vk, lParam))
                    return new(sent, Marshal.GetLastWin32Error());
                sent++;
            }
            return new(sent, 0);
        }
        // Background messages reserve the same key as SendInput. Cleanup retains Sender
        // from the successful Down so it releases the original window, not a new target.
        var result = Ownership.Submit(owner, new[] { new OwnedKeyCommand(key.Scancode, key.Vk, !isKeyUp) },
            Sender, IsUserPhysicallyHolding, affectsPhysicalKeyState: false,
            route: new("background-postmessage", identity));
        if (isKeyUp && result.SubmittedCount == 1 && result.Receipts?.FirstOrDefault() is { Completed: true } receipt)
            Ownership.AcknowledgeReceipt(owner, receipt.LeaseId);
        return result.SubmittedCount == 1;
    }

    public static async Task SendKeyPressAsync(string keyName, int holdDurationMs)
    {
        var owner = new InputOwner("LegacyPress");
        var scancode = GetScancode(keyName);
        var vk = GetVirtualKey(keyName);
        if (scancode == 0 && vk == 0 || !SendKey(owner, scancode, vk, false)) return;
        try
        {
            await Task.Delay(Math.Clamp(holdDurationMs, 20, 500));
        }
        finally
        {
            ReleaseOwnedKeys(owner);
            RetireOwner(owner);
        }
    }

    public static async Task SendBackgroundKeyPressAsync(IntPtr hwnd, string keyName, int holdDurationMs)
    {
        var owner = new InputOwner("LegacyBackgroundPress");
        if (!SendBackgroundKey(owner, hwnd, keyName, false)) return;
        try
        {
            await Task.Delay(Math.Clamp(holdDurationMs, 10, 500));
        }
        finally
        {
            ReleaseOwnedKeys(owner);
            RetireOwner(owner);
        }
    }

    /// <summary>Ordinary cleanup: release only this owner's injected keys, via their original route.</summary>
    public static int ReleaseOwnedKeys(InputOwner owner) => Ownership.ReleaseOwned(owner, IsUserPhysicallyHolding, ObservePhysical);

    /// <summary>Application safety/exit boundary. Failed releases remain registered for a later retry.</summary>
    public static int EmergencyReleaseAllHeldKeys() => Ownership.ReleaseAll(IsUserPhysicallyHolding, ObservePhysical);

    /// <summary>Compatibility alias for application-level emergency cleanup; channels must use ReleaseOwnedKeys.</summary>
    public static int ReleaseAllHeldKeys() => EmergencyReleaseAllHeldKeys();

    /// <summary>Legacy safety entry: only registered modifier injections may be released.</summary>
    public static int ReleaseStuckModifiers() => Ownership.ReleaseModifiers(IsUserPhysicallyHolding, ObservePhysical);
}
