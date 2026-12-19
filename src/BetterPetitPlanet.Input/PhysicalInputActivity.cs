using System.Drawing;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Input;

internal sealed class PhysicalInputActivity(TimeProvider clock, Func<WindowIdentity> getForeground,
    Func<GameKeyBindings> getGameKeys, Func<Point, WindowIdentity> getWindowAtPoint)
{
    private const int MaxWindowHistory = 16;
    internal const uint KeyboardInjected = 0x10; // LLKHF_INJECTED
    internal const uint MouseInjected = 0x01; // LLMHF_INJECTED
    private const uint LowerIntegrityInjected = 0x02;
    private readonly object _gate = new();
    private readonly Dictionary<ushort, WindowIdentity> _heldKeys = [];
    private readonly Dictionary<int, WindowIdentity> _heldButtons = [];
    private readonly Dictionary<WindowIdentity, Activity> _windows = [];
    private bool _available;

    public void SetAvailable(bool available)
    {
        lock (_gate)
        {
            _available = available;
            if (!available)
            {
                _heldKeys.Clear();
                _heldButtons.Clear();
                _windows.Clear();
            }
        }
    }

    public PhysicalInputSnapshot Read(in GameWindowSnapshot window)
    {
        var identity = new WindowIdentity(window.Handle, window.ProcessId);
        lock (_gate)
        {
            if (!_available || !window.AcceptsInput || identity != getForeground())
            {
                return default;
            }

            var keys = getGameKeys();
            bool movement = IsHeld(keys.MoveForward) || IsHeld(keys.MoveBackward) || IsHeld(keys.MoveLeft) || IsHeld(keys.MoveRight);
            bool mouse = _heldButtons.ContainsValue(identity);
            var activity = _windows.GetValueOrDefault(identity);
            return new PhysicalInputSnapshot(true, movement, mouse, activity.Command, activity.Pointer);
        }

        // Keep the physical keys separate so releasing one side leaves the other side held.
        bool IsHeld(ushort key) => IsPhysicalKeyHeld(key) || (key switch
        {
            0x10 => IsPhysicalKeyHeld(0xA0) || IsPhysicalKeyHeld(0xA1), // Shift
            0x11 => IsPhysicalKeyHeld(0xA2) || IsPhysicalKeyHeld(0xA3), // Control
            0x12 => IsPhysicalKeyHeld(0xA4) || IsPhysicalKeyHeld(0xA5), // Alt
            _ => false
        });

        bool IsPhysicalKeyHeld(ushort key) => _heldKeys.TryGetValue(key, out var owner) && owner == identity;
    }

    public static bool IsPhysicalKeyboard(uint flags) => (flags & (KeyboardInjected | LowerIntegrityInjected)) == 0;

    public ulong ReadHeldKeys(in GameWindowSnapshot window, ReadOnlySpan<ushort> virtualKeys)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(virtualKeys.Length, 64);
        var identity = new WindowIdentity(window.Handle, window.ProcessId);
        lock (_gate)
        {
            if (!_available || !window.AcceptsInput || identity != getForeground())
                return 0;

            ulong mask = 0;
            for (int i = 0; i < virtualKeys.Length; i++)
                if (_heldKeys.TryGetValue(virtualKeys[i], out var owner) && owner == identity)
                    mask |= 1UL << i;
            return mask;
        }
    }

    public void OnKeyboard(int message, ushort key, uint flags)
    {
        if (!IsPhysicalKeyboard(flags) || message is not (0x0100 or 0x0101 or 0x0104 or 0x0105))
        {
            return;
        }

        lock (_gate)
        {
            if (!_available)
            {
                return;
            }

            var owner = getForeground();
            if (message is 0x0100 or 0x0104 && owner.Handle != 0)
            {
                _heldKeys[key] = owner;
            }
            else
            {
                _heldKeys.Remove(key);
            }
            Stamp(owner, pointer: false);
        }
    }

    public void OnMouse(int message, uint buttonData, uint flags, Point point)
    {
        if ((flags & (MouseInjected | LowerIntegrityInjected)) != 0 || message is < 0x0200 or > 0x020E)
        {
            return;
        }

        lock (_gate)
        {
            if (!_available)
            {
                return;
            }

            var owner = getForeground();
            int button = message switch
            {
                0x0201 or 0x0202 => 1, // Left
                0x0204 or 0x0205 => 2, // Right
                0x0207 or 0x0208 => 3, // Middle
                0x020B or 0x020C => buttonData >> 16 == 2 ? 5 : 4,
                _ => 0
            };
            bool isDown = message is 0x0201 or 0x0204 or 0x0207 or 0x020B;
            // The low-level hook can run before the click activates its target window.
            if (isDown && getWindowAtPoint(point) is { Handle: not 0, ProcessId: not 0 } clicked)
            {
                owner = clicked;
            }
            if (button != 0)
            {
                if (isDown && owner.Handle != 0 && owner.ProcessId != 0)
                {
                    _heldButtons[button] = owner;
                }
                else
                {
                    _heldButtons.Remove(button);
                }
            }
            Stamp(owner, pointer: message == 0x0200);
        }
    }

    private void Stamp(WindowIdentity owner, bool pointer)
    {
        if (owner.Handle == 0 || owner.ProcessId == 0)
        {
            return;
        }
        if (!_windows.TryGetValue(owner, out var activity) && _windows.Count == MaxWindowHistory)
        {
            // Bound the foreground history. Only timestamps, never key histories, are retained per window.
            var oldest = _windows.MinBy(entry => Math.Max(entry.Value.Pointer ?? long.MinValue,
                entry.Value.Command ?? long.MinValue));
            _windows.Remove(oldest.Key);
        }

        long stamp = clock.GetTimestamp();
        _windows[owner] = pointer ? activity with { Pointer = stamp } : activity with { Command = stamp };
    }

    private readonly record struct Activity(long? Command, long? Pointer);
}
