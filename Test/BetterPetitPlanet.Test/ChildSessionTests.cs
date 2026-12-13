using System.IO;
using System.Windows;
using System.Windows.Controls;
using BetterPetitPlanet.View.Windows;
using BetterPetitPlanet.Core.ChildSession;
using BetterPetitPlanet.Core.Config;
using Newtonsoft.Json;
using Serilog;

namespace BetterPetitPlanet.Test;

public sealed class ChildSessionTests
{
    private static uint TestSession() => (uint)Random.Shared.Next(1_000_000, int.MaxValue);

    [Fact]
    public void SessionIdentityDistinguishesMissingFromAccessDenied()
    {
        Assert.Null(ChildSessionRuntime.NormalizeChildSessionId(0));
        Assert.Null(ChildSessionRuntime.NormalizeChildSessionId(uint.MaxValue));
        Assert.Equal(12u, ChildSessionRuntime.NormalizeChildSessionId(12));
        Assert.All(new[] { 2, 7022, 1168 }, code => Assert.True(ChildSessionRuntime.IsSessionUnavailableError(code)));
        Assert.False(ChildSessionRuntime.IsSessionUnavailableError(5));
    }

    [Fact]
    public void TaskArgumentsPreserveSessionAndQuoteTheDotnetEntryAssembly()
    {
        var dll = typeof(ChildSessionConfig).Assembly.Location;
        Assert.Equal($"\"{dll}\" --child-session 27",
            ChildSessionProcessLauncher.AssistantArguments(27, "dotnet.exe", dll));
        Assert.Equal("--child-session 27",
            ChildSessionProcessLauncher.AssistantArguments(27, "BetterPetitPlanet.exe", null));
        Assert.Throws<FileNotFoundException>(() =>
            ChildSessionProcessLauncher.AssistantArguments(27, "dotnet.exe", null));
    }

    [Fact]
    public void GroupPolicyOverridesLocalSettingInBothDirections()
    {
        var blocked = Assert.Single(ChildSessionEnvironmentCheck.Evaluate(1, 0, 0, "termsrv.dll", "Professional"));
        Assert.Contains("gpedit.msc", blocked.Detail);
        Assert.Null(blocked.Command);
        Assert.Empty(ChildSessionEnvironmentCheck.Evaluate(0, 1, 1, "termsrv.dll", "Professional"));
    }

    [Fact]
    public void LocalDenialHelloAndWrapperAreReportedTogether()
    {
        var issues = ChildSessionEnvironmentCheck.Evaluate(null, 1, 2, @"%ProgramFiles%\RDPWrap\RDPWRAP.dll", "Professional");
        Assert.Contains(issues, i => i.Command?.Contains("fDenyTSConnections -Value 0") == true);
        Assert.Contains(issues, i => i.Detail.Contains("Windows Hello"));
        Assert.Contains(issues, i => i.Detail.Contains("rdpwrap.dll"));
        Assert.Contains(ChildSessionEnvironmentCheck.Evaluate(null, 0, null, "termsrv.dll", "CoreSingleLanguage"),
            issue => issue.Detail.Contains("家庭版"));
    }

    [Fact]
    public async Task ControlRoundTripReturnsOnlyNewLogEntries()
    {
        uint id = TestSession();
        var logs = new ChildSessionLog();
        using var logger = new LoggerConfiguration().WriteTo.Sink(logs).CreateLogger();
        using var server = new ChildSessionControlServer(id, (request, _) => Task.FromResult(
            new ChildControlResponse(id, true, null, true, true, [request.ModuleId!], logs.Since(request.LastLogSequence))));
        logger.Information("正在钓鱼\n等待咬钩");
        var first = await ChildSessionControlClient.SendAsync(id, new("start_module", "AutoFishing"));
        Assert.True(first.Succeeded && first.Capturing);
        Assert.Equal("AutoFishing", Assert.Single(first.Modules));
        var last = Assert.Single(first.Logs);
        Assert.Contains("正在钓鱼\n等待咬钩", last.Message);
        logger.Information("已收杆");
        var second = await ChildSessionControlClient.SendAsync(id, new("get_state", LastLogSequence: last.Sequence));
        Assert.Contains("已收杆", Assert.Single(second.Logs).Message);
    }

    [Fact]
    public async Task UnsupportedCommandCannotReachHandler()
    {
        uint id = TestSession();
        using var server = new ChildSessionControlServer(id, (_, _) => throw new InvalidOperationException("unexpected"));
        var response = await ChildSessionControlClient.SendAsync(id, new("invalid"));
        Assert.False(response.Succeeded);
        Assert.Equal("未知控制指令", response.Error);
    }

    [Fact]
    public async Task EmergencyCommandCanPassBlockedHeartbeat()
    {
        uint id = TestSession();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new ChildSessionControlServer(id, async (request, token) =>
        {
            if (request.Command == "get_state")
            {
                entered.TrySetResult();
                await stop.Task.WaitAsync(token);
            }
            if (request.Command == "stop_all") stop.TrySetResult();
            return new(id, true, null, false, false, [], []);
        });
        var poll = ChildSessionControlClient.SendAsync(id, new("get_state"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var result = await ChildSessionControlClient.SendAsync(id, new("stop_all"));
        Assert.True(result.Succeeded && (await poll).Succeeded);
    }

    [Fact]
    public void MouseFramePreservesSignedDeltasAndByteOrder()
    {
        var bytes = new byte[8];
        ChildSessionMouseInputTransport.Encode(bytes, 0x01020304, -2);
        Assert.Equal(new byte[] { 4, 3, 2, 1, 254, 255, 255, 255 }, bytes);
        Assert.Equal((0x01020304, -2), ChildSessionMouseInputTransport.Decode(bytes));
    }

    [Fact]
    public async Task MouseHandshakeRejectsWrongProcessBeforeCapture()
    {
        uint id = TestSession();
        using var server = new ChildSessionMouseInputServer(id, "PetitPlanet.exe");
        var client = new ChildSessionMouseInputClient();
        bool captured = false;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.RunAsync(id, "Other.exe", () => captured = true, CancellationToken.None));
        Assert.False(captured);
    }

    [Fact]
    public void LegacyConfigurationKeepsSettingsAndSafeDefaults()
    {
        var config = JsonConvert.DeserializeObject<AppConfig>("""{"General":{"AutoStartCapture":true}}""")!;
        Assert.True(config.General.AutoStartCapture);
        Assert.Equal((1920, 1080), (config.ChildSession.DesktopWidth, config.ChildSession.DesktopHeight));
        Assert.True(config.ChildSession.WatchModeEnabled && config.ChildSession.AudioMuted);
        Assert.True(config.ChildSession.AutoLaunchChildApp && !config.ChildSession.AutoLaunchGame);
        Assert.True(config.ChildSession.AutoCleanStartupApps);
        var copy = JsonConvert.DeserializeObject<AppConfig>(JsonConvert.SerializeObject(config))!;
        Assert.True(double.IsNaN(copy.ChildSession.WindowLeft));
    }

    [Fact]
    public async Task MonitorFitsCompactDefaultAndLargeLayoutsWithoutCreatingRdp()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var config = new ConfigService(configRelativePath: $"layout-{Guid.NewGuid():N}.json", readOnly: true);
                var service = new ChildSessionService(config);
                var window = new ChildSessionWindow(service);
                var root = (Grid)window.Content;
                foreach (var theme in new[] { "Warm", "Dark" })
                {
                    root.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri($"pack://application:,,,/BetterPetitPlanet;component/Resources/Petit{theme}Theme.xaml")
                    });
                    window.Refresh(ChildSessionState.Connected, 12,
                        new(12, true, null, true, true, ChildSessionModules.Names.Keys.ToArray(), []),
                        "一条较长的运行日志，应在提示中展示完整内容", "");
                    foreach (var size in new[] { new Size(520, 394), new Size(940, 530), new Size(1900, 1020) })
                    {
                        root.Measure(size);
                        root.Arrange(new Rect(size));
                        root.UpdateLayout();
                        Assert.True(root.RowDefinitions[1].ActualHeight > 60);
                        Assert.True(window.Desktop.ActualWidth <= size.Width);
                        Assert.Null(window.Desktop.Child);
                        Assert.False(window.Mouse3D.IsEnabled);
                        Assert.True(window.Mute.IsEnabled);
                    }
                }
                window.CloseMonitor();
                service.RequestStop();
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ReadOnlyChildCannotOverwriteAtomicHostSave()
    {
        string relative = $"child-{Guid.NewGuid():N}.json";
        string file = Path.Combine(AppContext.BaseDirectory, relative);
        try
        {
            var host = new ConfigService(configRelativePath: relative);
            await host.SaveAsync();
            var child = new ConfigService(configRelativePath: relative, readOnly: true);
            host.Config.ChildSession.WindowLeft = -210;
            host.Config.ChildSession.AudioMuted = false;
            await Task.WhenAll(host.SaveAsync(), child.SaveAsync());
            await child.InitializeAsync();
            Assert.Equal(-210, child.Config.ChildSession.WindowLeft);
            Assert.False(child.Config.ChildSession.AudioMuted);
            Assert.Empty(Directory.GetFiles(AppContext.BaseDirectory, relative + ".*.tmp"));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void StartupCleanerParsesCommandLinesAndEnforcesSessionAndAllowlistGuards()
    {
        Assert.Equal("steam", ChildSessionProcessCleaner.ExtractExecutableName("\"C:\\Program Files (x86)\\Steam\\steam.exe\" -silent"));
        Assert.Equal("Docker Desktop", ChildSessionProcessCleaner.ExtractExecutableName("C:\\Program Files\\Docker\\Docker\\Docker Desktop.exe --autostart"));
        Assert.Null(ChildSessionProcessCleaner.ExtractExecutableName("C:\\Windows\\System32\\script.bat"));
        Assert.Null(ChildSessionProcessCleaner.ExtractExecutableName(""));

        var startups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "steam", "explorer", "PetitPlanet", "BetterPetitPlanet" };

        // Same child session + third-party startup app => clean
        Assert.True(ChildSessionProcessCleaner.ShouldCleanProcess("steam", 5000, 2, 2, 1, 9000, "PetitPlanet", startups));
        // Main console session 1 => never touch
        Assert.False(ChildSessionProcessCleaner.ShouldCleanProcess("steam", 5000, 1, 2, 1, 9000, "PetitPlanet", startups));
        // Child session equals console session => never touch
        Assert.False(ChildSessionProcessCleaner.ShouldCleanProcess("steam", 5000, 1, 1, 1, 9000, "PetitPlanet", startups));
        // Protected system process or app/game/self => never touch
        Assert.False(ChildSessionProcessCleaner.ShouldCleanProcess("explorer", 5001, 2, 2, 1, 9000, "PetitPlanet", startups));
        Assert.False(ChildSessionProcessCleaner.ShouldCleanProcess("PetitPlanet", 5002, 2, 2, 1, 9000, "PetitPlanet", startups));
        Assert.False(ChildSessionProcessCleaner.ShouldCleanProcess("BetterPetitPlanet", 5003, 2, 2, 1, 9000, "PetitPlanet", startups));
        Assert.False(ChildSessionProcessCleaner.ShouldCleanProcess("steam", 9000, 2, 2, 1, 9000, "PetitPlanet", startups));
    }
}
