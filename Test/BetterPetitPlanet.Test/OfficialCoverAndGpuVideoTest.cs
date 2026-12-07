using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Web;
using BetterPetitPlanet.View.Controls;

namespace BetterPetitPlanet.Test;

public class OfficialCoverAndGpuVideoTest
{
    [Fact]
    public async Task HoYoPlayFetch_And_GpuVideoPlayer_RendersFirstFrame()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "bpp_hoyoplay_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            // Seed a legacy 5K website mp4 to verify cleanup
            var legacyMp4 = Path.Combine(tempDir, "kv_bg_legacy123456.mp4");
            await File.WriteAllBytesAsync(legacyMp4, new byte[128]);

            var service = new OfficialCoverService(null, tempDir);
            var visuals = await service.FetchLatestCoverVisualsAsync(downloadVideo: true);

            Assert.True(visuals.IsHoYoPlayBackground, "Expected HoYoPlay background source.");
            Assert.False(string.IsNullOrWhiteSpace(visuals.BackgroundUrl));
            Assert.False(string.IsNullOrWhiteSpace(visuals.VideoUrl));
            Assert.False(string.IsNullOrWhiteSpace(visuals.LocalVideoPath));
            Assert.True(File.Exists(visuals.LocalVideoPath!), "Expected downloaded HoYoPlay video file.");
            Assert.False(File.Exists(legacyMp4), "Expected legacy kv_bg_*.mp4 to be cleaned up.");

            // Verify GetCachedVisuals reads back synchronously
            var cached = service.GetCachedVisuals();
            Assert.True(cached.IsHoYoPlayBackground);
            Assert.Equal(visuals.LocalVideoPath, cached.LocalVideoPath);

            // End-to-end STA GPU pipeline verification (WinRT MediaPlayer -> D3D11 -> D3D9Ex -> D3DImage)
            Exception? staError = null;
            int width = 0;
            int height = 0;
            bool firstFrameRendered = false;
            string? mediaFailedMsg = null;

            var done = new ManualResetEventSlim(false);
            var staThread = new Thread(() =>
            {
                Dispatcher? dispatcher = null;
                GpuVideoPlayerControl? player = null;
                try
                {
                    dispatcher = Dispatcher.CurrentDispatcher;
                    player = new GpuVideoPlayerControl();
                    player.MediaOpened += (_, _) =>
                    {
                        width = player.NaturalVideoWidth;
                        height = player.NaturalVideoHeight;
                    };
                    player.FirstFrameRendered += (_, _) =>
                    {
                        firstFrameRendered = true;
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                    };
                    player.MediaFailed += (_, msg) =>
                    {
                        mediaFailedMsg = msg;
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                    };

                    var timeoutTimer = new DispatcherTimer(
                        TimeSpan.FromSeconds(10),
                        DispatcherPriority.Normal,
                        (_, _) => dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal),
                        dispatcher);
                    timeoutTimer.Start();

                    player.Open(visuals.LocalVideoPath!, autoPlay: true);
                    Dispatcher.Run();
                    timeoutTimer.Stop();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
                finally
                {
                    player?.Dispose();
                    done.Set();
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "STA GPU video verification timed out.");
            Assert.Null(staError);
            Assert.Null(mediaFailedMsg);
            Assert.True(firstFrameRendered, "Expected GpuVideoPlayerControl to render at least one GPU frame.");
            Assert.True(width > 0 && width <= 4096, $"Expected hardware-decodable width <= 4096, got {width}.");
            Assert.True(height > 0 && height <= 2160, $"Expected height <= 2160, got {height}.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
