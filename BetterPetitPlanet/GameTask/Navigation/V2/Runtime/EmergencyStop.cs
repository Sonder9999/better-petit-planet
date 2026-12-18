using System;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed class EmergencyStop
{
    private readonly object _gate = new();
    private OwnedInputSession? _active;
    private bool _registered, _exiting;
    public event Action? Stopped;
    public bool IsReady { get { lock (_gate) return _registered && !_exiting; } }
    public Task Completion { get { lock (_gate) return _active?.Completion ?? Task.CompletedTask; } }

    internal void SetRegistered(bool registered)
    {
        lock (_gate)
        {
            _registered = registered;
            if (!registered) _active?.RequestStop();
        }
    }

    internal void Attach(OwnedInputSession session)
    {
        lock (_gate)
        {
            if (!_registered || _exiting) throw new InvalidOperationException("F12Unavailable");
            if (_active != null) throw new InvalidOperationException(_active.ReleaseFault ? "ReleaseFault" : "Busy");
            _active = session;
        }
    }

    internal void Detach(OwnedInputSession session)
    {
        lock (_gate) if (_active == session && !session.ReleaseFault) _active = null;
    }

    public void RequestStop(Guid runId)
    {
        lock (_gate) if (_active?.RunId == runId) _active.RequestStop();
    }

    public void Signal()
    {
        lock (_gate) _active?.RequestStop();
        Stopped?.Invoke();
    }

    public void Shutdown(long deadlineMs)
    {
        lock (_gate)
        {
            _exiting = true;
            _active?.RequestStop(deadlineMs);
        }
    }
}
