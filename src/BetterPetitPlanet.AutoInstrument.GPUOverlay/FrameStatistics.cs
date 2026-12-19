namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

public sealed record GPUOverlayStatistics(long Frames, long DeviceCreations, double LastRenderMs,
    double LastPresentMs, double RenderP95Ms, double PresentP95Ms);

internal sealed class FrameStatistics
{
    private readonly object _gate = new();
    private readonly double[] _render = new double[180];
    private readonly double[] _present = new double[180];
    private long _frames;
    private long _deviceCreations;

    public void RecordDeviceCreation()
    {
        lock (_gate) _deviceCreations++;
    }

    public void Record(double renderMs, double presentMs)
    {
        lock (_gate)
        {
            int slot = (int)(_frames % _render.Length);
            _render[slot] = renderMs;
            _present[slot] = presentMs;
            _frames++;
        }
    }

    public GPUOverlayStatistics Capture()
    {
        lock (_gate)
        {
            int count = (int)Math.Min(_frames, _render.Length);
            if (count == 0)
                return new(0, _deviceCreations, 0, 0, 0, 0);

            int last = (int)((_frames - 1) % _render.Length);
            return new(_frames, _deviceCreations, _render[last], _present[last],
                Percentile95(_render, count), Percentile95(_present, count));
        }
    }

    private static double Percentile95(double[] samples, int count)
    {
        var sorted = samples[..count];
        Array.Sort(sorted);
        return sorted[(int)Math.Ceiling(count * 0.95) - 1];
    }
}
