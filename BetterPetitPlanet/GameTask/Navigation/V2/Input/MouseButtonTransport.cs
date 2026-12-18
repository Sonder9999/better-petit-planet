using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using BetterPetitPlanet.GameTask.AutoFishing;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Input;

public interface INativeInputTransport
{
    InputPhysicalObservation Observe(OwnedKeyCommand command, long epoch);
    OwnedKeySubmission SendKeys(IReadOnlyList<OwnedKeyCommand> commands);
    OwnedKeySubmission SendButtons(IReadOnlyList<OwnedKeyCommand> commands);
    OwnedKeySubmission SendMotion(int dx, int dy, int detents);
    bool Position(Point screen);
    Point ReadCursor();
}

// The monitor must outlive the last release, including shutdown recovery.
internal sealed class MouseButtonTransport(PlayerInputActivityMonitor monitor) : INativeInputTransport
{
    public InputPhysicalObservation Observe(OwnedKeyCommand command, long epoch)
    {
        if (command.Device == "mouse") return monitor.ObserveButton(command.Vk, epoch);
        var local = monitor.ObserveKey(command.Scancode, command.Vk, command.Extended, epoch);
        // Never switch observers on release. A pre-existing GUI observer can also
        // veto admission if it saw a physical hold before this session began.
        if (epoch != 0 || !local.Available || local.State == InputPhysicalState.Held) return local;
        var prior = HardwareInputSimulator.ObservePhysical(command.Scancode, command.Vk, command.Extended, 0);
        return prior.Available && prior.State is InputPhysicalState.Held or InputPhysicalState.Unknown
            ? local with { State = prior.State } : local;
    }

    public OwnedKeySubmission SendKeys(IReadOnlyList<OwnedKeyCommand> commands) =>
        HardwareInputSimulator.SendNativeBatch(commands, monitor.ObserveKey);

    public OwnedKeySubmission SendButtons(IReadOnlyList<OwnedKeyCommand> commands) =>
        Send(commands.Select(c => Mouse((c.Vk, c.IsDown) switch
        {
            (1, true) => User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN,
            (1, false) => User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP,
            (2, true) => User32.MOUSEEVENTF.MOUSEEVENTF_RIGHTDOWN,
            (2, false) => User32.MOUSEEVENTF.MOUSEEVENTF_RIGHTUP,
            _ => throw new ArgumentOutOfRangeException(nameof(commands))
        })).ToArray());

    public OwnedKeySubmission SendMotion(int dx, int dy, int detents) => Send([detents == 0
        ? Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_MOVE, dx, dy)
        : Mouse(User32.MOUSEEVENTF.MOUSEEVENTF_WHEEL, wheel: checked(detents * 120))]);

    private static User32.INPUT Mouse(User32.MOUSEEVENTF flags, int dx = 0, int dy = 0, int wheel = 0) => new()
    {
        type = User32.INPUTTYPE.INPUT_MOUSE,
        mi = new User32.MOUSEINPUT
        {
            dx = dx, dy = dy, mouseData = wheel, dwFlags = flags,
            dwExtraInfo = (IntPtr)HardwareInputSimulator.AutomationInputMarker
        }
    };

    private static OwnedKeySubmission Send(User32.INPUT[] inputs)
    {
        uint count = User32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<User32.INPUT>());
        return new(count, count == inputs.Length ? 0 : Marshal.GetLastWin32Error());
    }

    public bool Position(Point screen) => User32.SetCursorPos(screen.X, screen.Y);
    public Point ReadCursor() => User32.GetCursorPos(out var cursor)
        ? new(cursor.X, cursor.Y) : throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
}
