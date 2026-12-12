using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.GameTask.Music.Rendering;
using BetterPetitPlanet.GameTask.Music.Skins;
using BetterPetitPlanet.View.Controls.Music;
using Xunit;
using Xunit.Abstractions;
using UiButton = Wpf.Ui.Controls.Button;

namespace BetterPetitPlanet.Test;

public class InstrumentSkinPerfAndUiTest
{
    private readonly ITestOutputHelper _output;

    public InstrumentSkinPerfAndUiTest(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void MusicDefaultSkin_ShouldDecodePreviewAndAllNativeAssetsWithoutDiagnostic()
    {
        Exception? threadEx = null;
        string? diagnostic = null;
        bool hasPreview = false;

        RunOnStaThread(() =>
        {
            try
            {
                hasPreview = MusicDefaultSkin.PreviewBitmap != null;
                diagnostic = MusicDefaultSkin.ResourceDiagnostic;
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });

        Assert.Null(threadEx);
        Assert.True(hasPreview, "MusicDefaultSkin.PreviewBitmap (skin-previews/nahida.jpg) should decode cleanly.");
        Assert.True(string.IsNullOrEmpty(diagnostic), $"Unexpected diagnostic: {diagnostic}");
    }

    [Fact]
    public void PetitPillButtonStyles_ShouldInheritWpfUiButtonTemplate()
    {
        Exception? threadEx = null;
        RunOnStaThread(() =>
        {
            try
            {
                var app = Application.Current ?? new Application();
                var merged = app.Resources;
                merged.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Dark });
                merged.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
                merged.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/BetterPetitPlanet;component/Resources/PetitWarmTheme.xaml", UriKind.Absolute)
                });
                merged.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/BetterPetitPlanet;component/Resources/PetitControls.xaml", UriKind.Absolute)
                });
                merged.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/BetterPetitPlanet;component/Resources/PetitPlanningControls.xaml", UriKind.Absolute)
                });
                merged.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/BetterPetitPlanet;component/Resources/PetitWikiControls.xaml", UriKind.Absolute)
                });

                foreach (string starseaKey in new[]
                {
                    "ZoneThumbBtnStyle",
                    "DetailIsletPillStyle",
                    "MapGhostBtnStyle",
                    "BadgeClickBtnStyle"
                })
                {
                    Assert.NotNull(merged[starseaKey] as Style);
                }

                foreach (string key in new[]
                {
                    "PetitPrimaryPillButtonStyle",
                    "PetitSecondaryPillButtonStyle",
                    "PetitDarkPillButtonStyle",
                    "PetitTodoIconButtonStyle"
                })
                {
                    var style = merged[key] as Style;
                    Assert.NotNull(style);
                    var btn = new UiButton
                    {
                        Style = style,
                        Icon = new Wpf.Ui.Controls.SymbolIcon { Symbol = Wpf.Ui.Controls.SymbolRegular.Edit24 }
                    };
                    btn.ApplyTemplate();
                    var iconPresenter = btn.Template?.FindName("IconPresenter", btn);
                    Assert.NotNull(iconPresenter);
                }
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });

        Assert.Null(threadEx);
    }

    [Fact]
    public void GpuPlayfieldPreview_OffscreenBenchmark_ReportsFpsFrameTimeAndCpuUsage()
    {
        Exception? threadEx = null;
        long frames = 0;
        double renderP50 = 0, renderP95 = 0, intervalAvg = 0;
        double elapsedSec = 0;
        double cpuPercent = 0;
        double memMb = 0;
        string? gpuFailure = null;

        RunOnStaThread(() =>
        {
            Window? window = null;
            MusicGpuPlayfieldControl? gpuControl = null;
            DispatcherTimer? timer = null;
            try
            {
                gpuControl = new MusicGpuPlayfieldControl { Width = 720, Height = 420 };
                var previewSource = new MusicPreviewSource(loopDurationMs: 9000.0);
                previewSource.Seek(2400.0);
                previewSource.Start();

                var layout = new MusicOverlayLayoutConfig
                {
                    X = 0, Y = 0, Width = 1, Height = 1, Scale = 1, JudgementLine = 0.78
                };
                var effects = new MusicOverlayEffectsConfig();

                window = new Window
                {
                    Width = 740,
                    Height = 460,
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    WindowStyle = WindowStyle.None,
                    Content = gpuControl
                };
                window.Show();

                gpuControl.SetChartIndex(previewSource.ChartIndex);
                gpuControl.SetParameters(layout, effects, 3000, 0, MusicSkin.Default);

                var proc = Process.GetCurrentProcess();
                var cpuStart = proc.TotalProcessorTime;
                var sw = Stopwatch.StartNew();

                var frame = new DispatcherFrame();
                timer = new DispatcherTimer(DispatcherPriority.Render)
                {
                    Interval = TimeSpan.FromMilliseconds(20)
                };
                timer.Tick += (_, _) =>
                {
                    double nowMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
                    gpuControl.UpdateSnapshot(previewSource.CaptureSnapshot(nowMs));
                    if (sw.ElapsedMilliseconds >= 1500)
                    {
                        timer.Stop();
                        frame.Continue = false;
                    }
                };
                timer.Start();
                Dispatcher.PushFrame(frame);

                sw.Stop();
                var cpuEnd = proc.TotalProcessorTime;
                elapsedSec = sw.Elapsed.TotalSeconds;
                cpuPercent = (cpuEnd - cpuStart).TotalSeconds / (elapsedSec * Environment.ProcessorCount) * 100.0;
                memMb = proc.WorkingSet64 / (1024.0 * 1024.0);

                var host = gpuControl.Host;
                gpuFailure = host?.Failure?.Message;
                if (host != null)
                {
                    var stats = host.Statistics;
                    frames = stats.Frames;
                    renderP50 = stats.RenderP50Ms;
                    renderP95 = stats.RenderP95Ms;
                    intervalAvg = stats.PresentReturnIntervalAvgMs;
                }
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
            finally
            {
                timer?.Stop();
                gpuControl?.Reset();
                gpuControl?.ReleaseSkinResources();
                window?.Close();
            }
        });

        Assert.Null(threadEx);
        Assert.Null(gpuFailure);
        double fps = elapsedSec > 0 ? frames / elapsedSec : 0;
        _output.WriteLine($"GPU Preview Offscreen Benchmark ({elapsedSec:F2}s): frames={frames}, fps={fps:F1}, renderP50={renderP50:F2}ms, renderP95={renderP95:F2}ms, presentIntervalAvg={intervalAvg:F2}ms, cpu={cpuPercent:F1}%, workingSet={memMb:F1}MB");
        Assert.True(frames > 20, $"Expected GPU preview to render >20 frames in {elapsedSec:F2}s, got {frames}");
        Assert.True(renderP95 < 16.67, $"Expected GPU render P95 < 16.67ms, got {renderP95:F2}ms");
    }

    private static void RunOnStaThread(Action action)
    {
        var thread = new Thread(() =>
        {
            action();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(15));
    }
}
