using BetterPetitPlanet.AutoInstrument.Skins;

namespace BetterPetitPlanet.AutoInstrument.Rendering;

public interface IAutoInstrumentGPUOverlayBackend : IDisposable
{
    Exception? Failure { get; }
    void Publish(InstrumentRenderSnapshot snapshot, InstrumentSkin skin, ReadOnlySpan<InstrumentHitEvent> hits);
    void Stop();
}
