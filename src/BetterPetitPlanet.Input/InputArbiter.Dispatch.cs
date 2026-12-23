using System.Diagnostics;
using System.Drawing;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Input;

public sealed partial class InputArbiter
{
    public bool ActionDown(InputLease lease, GameAction action) => Press(lease, 0, pulse: false, action);
    public bool ActionUp(InputLease lease, GameAction action) => ReleaseButton(lease, 0, action);
    public bool TapAction(InputLease lease, GameAction action) => Press(lease, 0, pulse: true, action);

    public bool ApplyActions(InputLease lease, ReadOnlySpan<GameActionTransition> transitions)
    {
        ArgumentNullException.ThrowIfNull(lease);
        const int maxTransitions = 32;
        if (transitions.Length is 0 or > maxTransitions)
            return false;

        lock (_gate)
        {
            if (!TryGetInputWindow(lease, out var window, out _))
                return false;

            Span<InputTransition> native = stackalloc InputTransition[transitions.Length];
            Span<int> controls = stackalloc int[transitions.Length];
            int releaseCount = 0;
            int index = 0;
            var bindings = GameKeys;
            foreach (var (action, isDown) in transitions)
            {
                if (!isDown)
                {
                    if (index != releaseCount)
                        return false;
                    int control = FindHeldAction(action);
                    if (control == 0 || controls[..releaseCount].Contains(control))
                        return false;
                    controls[index] = control;
                    native[index++] = new(_held[control].Button, false);
                    releaseCount++;
                    continue;
                }

                ushort key = bindings.Resolve(action);
                int heldControl = FindHeldAction(action);
                var releases = controls[..releaseCount];
                if (key is 0 or WindowsInputTransport.F12 or > 0xFE ||
                    (heldControl != 0 && !releases.Contains(heldControl)) ||
                    (_held.ContainsKey(key) && !releases.Contains(key)) ||
                    controls[releaseCount..index].Contains(key) ||
                    _transport.MapKey(window.Handle, key) is not { } button)
                {
                    return false;
                }

                // Two virtual keys may resolve to the same scan code.
                foreach (var (control, held) in _held)
                    if (held.Button == button && !releases.Contains(control))
                        return false;
                foreach (var prior in native[releaseCount..index])
                    if (prior.Button == button)
                        return false;

                controls[index] = key;
                native[index++] = new(button, true);
            }

            if (!TryGetInputWindow(lease, out _, out _) || IsAdmissionFrozen)
                return false;

            int sent = _transport.Send(native);
            for (int i = 0; i < sent; i++)
            {
                if (native[i].IsDown)
                    _held.Add(controls[i], new(native[i].Button, transitions[i].Action));
                else
                    _held.Remove(controls[i]);
            }
            if (sent == transitions.Length)
                return true;

            // Retain ownership of the acknowledged prefix until it has been released.
            RevokeLease();
            return false;
        }
    }

    public bool KeyDown(InputLease lease, ushort virtualKey) => Press(lease, virtualKey, pulse: false);
    public bool KeyUp(InputLease lease, ushort virtualKey) => ReleaseButton(lease, virtualKey);
    public bool TapKey(InputLease lease, ushort virtualKey) => Press(lease, virtualKey, pulse: true);
    public bool LeftDown(InputLease lease) => Press(lease, LeftButton, pulse: false);
    public bool LeftUp(InputLease lease) => ReleaseButton(lease, LeftButton);
    public bool LeftClick(InputLease lease) => Press(lease, LeftButton, pulse: true);
    public bool PostLeftDownNormalized(InputLease lease, double x, double y) => PostLeft(lease, x, y, pulse: false);
    public bool PostLeftClickNormalized(InputLease lease, double x, double y) => PostLeft(lease, x, y, pulse: true);
    public bool PostLeftUpNormalized(InputLease lease, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            if (!ReferenceEquals(_active?.Lease, lease))
                return false;
            if (!_held.TryGetValue(PostLeftButton, out var held))
                return false;
            if (SendRelease(PostLeftButton, held))
                return true;

            RevokeLease();
            return false;
        }
    }
    public bool RightClick(InputLease lease) => Press(lease, RightButton, pulse: true);

    private bool PostLeft(InputLease lease, double x, double y, bool pulse)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!double.IsFinite(x) || x < 0 || x > 1 || !double.IsFinite(y) || y < 0 || y > 1)
            return false;

        lock (_gate)
        {
            if (!TryGetBackgroundWindow(lease, out var window, out _) || IsAdmissionFrozen)
                return false;
            if (_held.ContainsKey(PostLeftButton))
                return false;

            var client = window.ClientScreenRect;
            int clientX = (int)Math.Round(x * (client.Width - 1));
            int clientY = (int)Math.Round(y * (client.Height - 1));
            if (!_transport.PostLeftButton(window.Handle, clientX, clientY, isDown: true))
                return false;

            var target = new PostMouseTarget(window.Handle, clientX, clientY);
            if (!pulse)
            {
                _held.Add(PostLeftButton, new HeldInput(new InputButton(InputButtonKind.LeftMouse), null, target));
                return true;
            }

            if (_transport.PostLeftButton(window.Handle, clientX, clientY, isDown: false))
                return true;

            // Retain ownership of the acknowledged down message until an up message is accepted.
            _held.Add(PostLeftButton, new HeldInput(new InputButton(InputButtonKind.LeftMouse), null, target));
            RevokeLease();
            return false;
        }
    }

    public bool MoveCursorNormalized(InputLease lease, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!double.IsFinite(x) || x < 0 || x > 1 || !double.IsFinite(y) || y < 0 || y > 1)
        {
            return false;
        }

        lock (_gate)
        {
            if (!TryGetInputWindow(lease, out var window, out _))
            {
                return false;
            }

            var client = window.ClientScreenRect;
            var point = new Point(client.X + (int)Math.Round(x * (client.Width - 1)),
                client.Y + (int)Math.Round(y * (client.Height - 1)));
            return !IsAdmissionFrozen && _transport.MoveCursor(point);
        }
    }

    public bool ScrollWheel(InputLease lease, int detents)
    {
        if (detents is < -10 or > 10 or 0) return false;
        lock (_gate)
        {
            return TryGetInputWindow(lease, out _, out _) && !IsAdmissionFrozen && _transport.ScrollWheel(detents);
        }
    }

    public bool ConfineCursorNormalized(InputLease lease, double x, double y, int halfExtentPx)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!double.IsFinite(x) || x < 0 || x > 1 || !double.IsFinite(y) || y < 0 || y > 1 ||
            halfExtentPx is < 0 or > 128)
        {
            return false;
        }

        lock (_gate)
        {
            if (!TryGetInputWindow(lease, out var window, out _) || IsAdmissionFrozen)
                return false;
            var client = window.ClientScreenRect;
            int sx = client.X + (int)Math.Round(x * (client.Width - 1));
            int sy = client.Y + (int)Math.Round(y * (client.Height - 1));
            var clip = new Rectangle(sx - halfExtentPx, sy - halfExtentPx, halfExtentPx * 2 + 1, halfExtentPx * 2 + 1);
            if (!_transport.SetCursorClip(clip))
                return false;
            _cursorClipped = true;
            return true;
        }
    }

    public bool ReleaseCursorConfinement(InputLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            if (!ReferenceEquals(_active?.Lease, lease))
                return false;
            if (!_cursorClipped)
                return true;
            _cursorClipped = false;
            return _transport.SetCursorClip(null);
        }
    }

    public bool IsCursorNearNormalized(InputLease lease, double x, double y, int tolerancePx)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!double.IsFinite(x) || x < 0 || x > 1 || !double.IsFinite(y) || y < 0 || y > 1 || tolerancePx < 0)
            return false;

        lock (_gate)
        {
            if (!TryGetInputWindow(lease, out var window, out _) || IsAdmissionFrozen)
                return false;
            if (!_transport.GetCursorPosition(out var actual))
                return true;
            var client = window.ClientScreenRect;
            if (!client.Contains(actual))
                return false;
            int sx = client.X + (int)Math.Round(x * (client.Width - 1));
            int sy = client.Y + (int)Math.Round(y * (client.Height - 1));
            return Math.Abs(actual.X - sx) <= tolerancePx && Math.Abs(actual.Y - sy) <= tolerancePx;
        }
    }

    public bool MoveCursorRelative(InputLease lease, int dx, int dy)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (dx is < -MaxRelativeMouseDelta or > MaxRelativeMouseDelta ||
            dy is < -MaxRelativeMouseDelta or > MaxRelativeMouseDelta || (dx == 0 && dy == 0))
        {
            return false;
        }

        lock (_gate)
        {
            return TryGetInputWindow(lease, out _, out _) && !IsAdmissionFrozen && _transport.MoveCursorRelative(dx, dy);
        }
    }

    private bool Press(InputLease lease, int control, bool pulse, GameAction? action = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            if (!TryGetInputWindow(lease, out var window, out _))
            {
                return false;
            }

            if (action is { } gameAction)
            {
                // A held action keeps its original physical key until its acknowledged release.
                if (FindHeldAction(gameAction) != 0)
                {
                    return !pulse;
                }
                control = GameKeys.Resolve(gameAction);
            }
            if (control is 0 or WindowsInputTransport.F12 or > 0xFE)
            {
                return false;
            }
            if (_held.TryGetValue(control, out var held))
            {
                return !pulse && held.Action == action;
            }

            InputButton? mapped = control switch
            {
                LeftButton => new InputButton(InputButtonKind.LeftMouse),
                RightButton => new InputButton(InputButtonKind.RightMouse),
                _ => _transport.MapKey(window.Handle, (ushort)control)
            };
            if (mapped is not { } button || _held.Values.Any(held => held.Button == button) ||
                (control > 0 && !TryGetInputWindow(lease, out _, out _)) || IsAdmissionFrozen)
            {
                return false;
            }

            int sent = pulse
                ? _transport.Send([new(button, true), new(button, false)])
                : _transport.Send([new(button, true)]);
            if (sent == 1)
            {
                _held.Add(control, new HeldInput(button, action));
                if (pulse)
                {
                    // A partial batch owns the down event. Retain it until an up is accepted.
                    RevokeLease();
                }
            }
            return sent == (pulse ? 2 : 1);
        }
    }

    private int FindHeldAction(GameAction action)
    {
        foreach (var (control, held) in _held)
        {
            if (held.Action == action)
            {
                return control;
            }
        }
        return 0;
    }

    private bool ReleaseButton(InputLease lease, int control, GameAction? action = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            if (!ReferenceEquals(_active?.Lease, lease))
            {
                return false;
            }
            if (action is { } gameAction)
            {
                control = FindHeldAction(gameAction);
            }
            if (!_held.TryGetValue(control, out var held))
            {
                return false;
            }
            if (SendRelease(control, held))
            {
                return true;
            }

            RevokeLease();
            return false;
        }
    }
}
