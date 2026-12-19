using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Input;

public sealed record HotkeyDescriptor(string Id, string LocalizationKey);
public sealed record RegisteredHotkey(HotkeyDescriptor Descriptor, HotkeyChord? Chord, bool IsFixed = false);
public enum HotkeyChangeResult { Saved, Reserved, Invalid, Conflict, Unknown }

public interface IHotkeyRegistry
{
    event EventHandler? Changed;
    /// <summary>Physical key notification. Subscribers must return promptly and marshal work off the input thread.</summary>
    event Action<string>? Triggered;
    IReadOnlyList<RegisteredHotkey> Bindings { get; }
    void Register(HotkeyDescriptor descriptor);
    HotkeyChangeResult SetBinding(string id, HotkeyChord? chord);
    IDisposable SuspendFeatureHotkeys();
}

public sealed class HotkeyRegistry(IConfigService config) : IHotkeyRegistry
{
    public const string EmergencyStop = "EmergencyStop";
    private const HotkeyModifiers AllModifiers = HotkeyModifiers.Ctrl | HotkeyModifiers.Alt |
        HotkeyModifiers.Shift | HotkeyModifiers.Windows;

    private static readonly RegisteredHotkey Emergency =
        new(new(EmergencyStop, "UI.Hotkey.EmergencyStop"), new(HotkeyConfig.EmergencyStopKey), IsFixed: true);

    private readonly object _gate = new();
    private readonly Dictionary<string, HotkeyDescriptor> _descriptors = new(StringComparer.Ordinal);
    private readonly HashSet<ushort> _held = [];
    private RegisteredHotkey[] _bindings = [Emergency];
    private ImmutableDictionary<HotkeyChord, string> _dispatch = ImmutableDictionary<HotkeyChord, string>.Empty;
    private int _suspensions;

    public event EventHandler? Changed;
    public event Action<string>? Triggered;
    public IReadOnlyList<RegisteredHotkey> Bindings => Array.AsReadOnly(Volatile.Read(ref _bindings));

    public void Register(HotkeyDescriptor descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.LocalizationKey);
        lock (_gate)
        {
            if (descriptor.Id == EmergencyStop)
                throw new ArgumentException(nameof(EmergencyStop), nameof(descriptor));
            if (!_descriptors.TryAdd(descriptor.Id, descriptor))
            {
                if (_descriptors[descriptor.Id] != descriptor)
                    throw new InvalidOperationException("HotkeyDescriptorConflict");
                return;
            }
            Rebuild(config.Config.Hotkey);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public HotkeyChangeResult SetBinding(string id, HotkeyChord? chord)
    {
        lock (_gate)
        {
            if (id == EmergencyStop || chord?.Key == HotkeyConfig.EmergencyStopKey)
                return HotkeyChangeResult.Reserved;
            if (!_descriptors.ContainsKey(id))
                return HotkeyChangeResult.Unknown;
            if (chord is { } key && !IsValid(key))
                return HotkeyChangeResult.Invalid;
            if (chord.HasValue && _dispatch.TryGetValue(chord.Value, out string? owner) && owner != id)
                return HotkeyChangeResult.Conflict;

            var updated = config.Update(current => current with
            {
                Hotkey = current.Hotkey with
                {
                    ModuleBindings = (current.Hotkey.ModuleBindings?.ToImmutableDictionary(StringComparer.Ordinal) ??
                        ImmutableDictionary<string, HotkeyChord?>.Empty).SetItem(id, chord)
                }
            });
            Rebuild(updated.Hotkey);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return HotkeyChangeResult.Saved;
    }

    public IDisposable SuspendFeatureHotkeys()
    {
        Interlocked.Increment(ref _suspensions);
        return new Suspension(this);
    }

    internal void ObservePhysicalKey(ushort key, bool down)
    {
        // The existing low-level input monitor calls this serially for physical events only.
        if (!down)
        {
            _held.Remove(key);
            return;
        }

        if (!_held.Add(key) || Volatile.Read(ref _suspensions) != 0 || ModifierForKey(key) != HotkeyModifiers.None)
            return;

        HotkeyModifiers modifiers = HotkeyModifiers.None;
        foreach (ushort held in _held)
            modifiers |= ModifierForKey(held);

        if (Volatile.Read(ref _dispatch).TryGetValue(new(key, modifiers), out string? id))
        {
            foreach (Action<string> handler in Triggered?.GetInvocationList() ?? [])
            {
                try { handler(id); }
                catch (Exception error) { Trace.TraceWarning("Hotkey.TriggerFailed ErrorType={0}", error.GetType().Name); }
            }
        }
    }

    public static HotkeyModifiers ModifierForKey(ushort key) => key switch
    {
        0x10 or 0xA0 or 0xA1 => HotkeyModifiers.Shift,
        0x11 or 0xA2 or 0xA3 => HotkeyModifiers.Ctrl,
        0x12 or 0xA4 or 0xA5 => HotkeyModifiers.Alt,
        0x5B or 0x5C => HotkeyModifiers.Windows,
        _ => HotkeyModifiers.None
    };

    private static bool IsValid(HotkeyChord chord) => chord.Key is >= 0x08 and <= 0xFE &&
        chord.Key != HotkeyConfig.EmergencyStopKey && ModifierForKey(chord.Key) == HotkeyModifiers.None &&
        (chord.Modifiers & ~AllModifiers) == 0;

    private void Rebuild(HotkeyConfig settings)
    {
        var bindings = new List<RegisteredHotkey> { Emergency };
        var dispatch = ImmutableDictionary.CreateBuilder<HotkeyChord, string>();
        foreach (var descriptor in _descriptors.Values)
        {
            HotkeyChord? stored = settings.ModuleBindings?.GetValueOrDefault(descriptor.Id);
            if (stored is { } chord && (!IsValid(chord) || !dispatch.TryAdd(chord, descriptor.Id)))
                stored = null;
            bindings.Add(new(descriptor, stored));
        }
        Volatile.Write(ref _dispatch, dispatch.ToImmutable());
        Volatile.Write(ref _bindings, bindings.ToArray());
    }

    private sealed class Suspension(HotkeyRegistry owner) : IDisposable
    {
        private HotkeyRegistry? _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } registry)
                Interlocked.Decrement(ref registry._suspensions);
        }
    }
}
