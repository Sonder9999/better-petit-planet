using System;
using System.Threading;
using BetterPetitPlanet.MusicOverlay.Gpu;
using Vortice.Direct2D1;

namespace BetterPetitPlanet.Test;

public class MusicGpuIdleSleepTest
{
    private sealed class ToggleableContent : IGpuOverlayContent
    {
        private volatile bool _continuous;
        private int _renderCount;

        public bool NeedsContinuousRender => _continuous;
        public int RenderCount => Volatile.Read(ref _renderCount);

        public void SetContinuous(bool value) => _continuous = value;
        public void OnDeviceCreated(ID2D1DeviceContext context) { }
        public void OnDeviceDestroyed() { }
        public void Render(in GpuOverlayFrame frame) => Interlocked.Increment(ref _renderCount);
        public void Dispose() { }
    }

    [Fact]
    public void GpuOverlayHost_SleepsWhenIdle_WakesOnDirty_AndRunsWhenContinuous()
    {
        var content = new ToggleableContent();
        using var host = new GpuOverlayHost(content);
        host.SetBounds(-32000, -32000, 320, 180);
        host.Show();

        // Wait for initial static frame
        Assert.True(SpinWait.SpinUntil(() => content.RenderCount >= 1, TimeSpan.FromSeconds(3)),
            "Expected initial static frame to render.");

        // Let any initial WM_SIZE / Show settle, then verify zero spin over 250ms
        Thread.Sleep(80);
        int countAfterSettle = content.RenderCount;
        Thread.Sleep(250);
        Assert.Equal(countAfterSettle, content.RenderCount);

        // Explicit Wake() renders an on-demand update and goes back to sleep
        host.Wake();
        Assert.True(SpinWait.SpinUntil(() => content.RenderCount > countAfterSettle, TimeSpan.FromSeconds(2)),
            "Expected Wake() to render a dirty frame.");
        Thread.Sleep(80);
        int countAfterWake = content.RenderCount;
        Thread.Sleep(200);
        Assert.Equal(countAfterWake, content.RenderCount);

        // Enabling continuous mode resumes vsync-paced rendering
        content.SetContinuous(true);
        host.Wake();
        Assert.True(SpinWait.SpinUntil(() => content.RenderCount >= countAfterWake + 5, TimeSpan.FromSeconds(2)),
            "Expected continuous rendering to resume once NeedsContinuousRender becomes true.");
        Assert.Null(host.Failure);
    }
}
