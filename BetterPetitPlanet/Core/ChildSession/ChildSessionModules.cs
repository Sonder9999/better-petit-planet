using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoDialogue;
using BetterPetitPlanet.GameTask.AutoPick;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Music.Service;
using Serilog;

namespace BetterPetitPlanet.Core.ChildSession;

internal sealed class ChildSessionModules(
    IConfigService config, GameProcessDetector game, GameTaskManager capture,
    AutoPickTrigger pickup, AutoDialogueTrigger dialogue, MusicSessionCoordinator music,
    IAutoFishingService fishing, IAutoTreeService tree, IAutoFlowerService flower,
    IBeachcombingService beach, IBugCatchingService bugs, IVisionLabService vision,
    IRhythmGameService rhythm, IMapScannerService scanner, ITreeFlowerFarmService farm)
{
    internal static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["AutoFishing"] = "自动钓鱼", ["AutoPick"] = "自动拾取", ["AutoDialogue"] = "自动对话",
        ["AutoTree"] = "自动砍树", ["AutoFlower"] = "自动采花", ["CoastalPatrol"] = "沿岸往返",
        ["Beachcombing"] = "自动赶海", ["BugCatching"] = "自动捉虫"
    };

    private readonly Dictionary<string, IBetaModuleService> _modules = new()
    {
        ["AutoFishing"] = fishing, ["AutoTree"] = tree, ["AutoFlower"] = flower,
        ["Beachcombing"] = beach, ["BugCatching"] = bugs
    };
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private CancellationTokenSource _admission = new();
    private CancellationTokenSource? _patrol;
    private Task _patrolTask = Task.CompletedTask;
    public Task PatrolCompletion => _patrolTask;

    private bool Running(string id) => id switch
    {
        "AutoPick" => pickup.IsEnabled && capture.IsRunning,
        "AutoDialogue" => dialogue.IsEnabled && capture.IsRunning,
        "CoastalPatrol" => !_patrolTask.IsCompleted,
        _ => _modules[id].IsRunning
    };

    public async Task<ChildControlResponse> HandleAsync(uint id, ChildControlRequest request, ChildSessionLog logs,
        ChildSessionMouseInputServer mouse, CancellationToken token)
    {
        switch (request.Command)
        {
            case "stop_all":
            case "shutdown":
                mouse.StopForwarding();
                await EmergencyStopAsync();
                break;
            case "start_module":
            case "stop_module":
                var module = request.ModuleId;
                if (module == null || !Names.ContainsKey(module)) return ChildControlResponse.Failure(id, "未知模块");
                bool start = request.Command == "start_module";
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Volatile.Read(ref _admission).Token))
                {
                    await _changes.WaitAsync(linked.Token);
                    try
                    {
                        await _dispatcher.InvokeAsync(() => ChangeAsync(module, start, linked.Token),
                            DispatcherPriority.Normal, linked.Token).Task.Unwrap();
                    }
                    finally { _changes.Release(); }
                }
                Log.Information("{Module} 已{Action}", Names[module], start ? "启动" : "停止");
                break;
            case "launch_game":
                if (!game.IsGameRunning())
                {
                    var path = ChildSessionProcessLauncher.GamePath(config.Config.General);
                    using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                    {
                        WorkingDirectory = System.IO.Path.GetDirectoryName(path)!, UseShellExecute = false
                    }) ?? throw new InvalidOperationException("游戏启动失败");
                }
                break;
        }

        return new(id, true, null, game.IsGameRunningCached(), SharedGameCaptureService.Default.IsRunning,
            Names.Keys.Where(Running).ToArray(), logs.Since(request.LastLogSequence), Environment.ProcessId);
    }

    private async Task ChangeAsync(string id, bool start, CancellationToken token)
    {
        if (HardwareInputSimulator.IsClosing) throw new InvalidOperationException("分身正在退出");
        if (start && !game.IsGameRunning()) throw new InvalidOperationException("请先启动游戏");
        token.ThrowIfCancellationRequested();
        switch (id)
        {
            case "AutoPick":
            case "AutoDialogue":
                if (start && !capture.AcquireSession(id))
                {
                    capture.ReleaseSession(id);
                    throw new InvalidOperationException("无法启动游戏捕获");
                }
                if (id == "AutoPick") pickup.IsEnabled = start;
                else dialogue.IsEnabled = start;
                if (!start) capture.ReleaseSession(id);
                break;
            case "CoastalPatrol":
                if (!start)
                {
                    CancelPatrol();
                    await _patrolTask;
                }
                else if (_patrolTask.IsCompleted)
                {
                    if (!game.IsGameForeground()) throw new InvalidOperationException("请将游戏切到分身前台");
                    if (fishing.IsRunning) throw new InvalidOperationException("请先停止自动钓鱼");
                    _patrol?.Dispose();
                    _patrol = new();
                    var patrolToken = _patrol.Token;
                    _patrolTask = Task.Run(() => PatrolAsync(patrolToken));
                }
                break;
            default:
                if (start && id == "AutoFishing" && !_patrolTask.IsCompleted)
                    throw new InvalidOperationException("请先停止沿岸往返");
                var service = _modules[id];
                var result = start ? await service.StartAsync(token) : await service.StopAsync(token);
                if (start && token.IsCancellationRequested) await service.StopAsync();
                if (service.IsRunning != start) throw new InvalidOperationException(result);
                break;
        }
    }

    public void CancelPatrol() => _patrol?.Cancel();

    // The user aligns the camera with a straight shoreline before starting.
    private async Task PatrolAsync(CancellationToken token)
    {
        var owner = new InputOwner("CoastalPatrol");
        double distance = config.Config.ChildSession.PatrolDistance;
        int duration = StepCalibrationProfile.Default.ComputeDurationMs(
            double.IsFinite(distance) ? Math.Clamp(distance, 1, 50) : 5, LabMoveMode.Walk);
        try
        {
            for (string key = "D"; !token.IsCancellationRequested; key = key == "D" ? "A" : "D")
            {
                if (!AutomationInputHelper.TryKeyDown(game, owner, key)) break;
                try
                {
                    long end = Environment.TickCount64 + duration;
                    while (Environment.TickCount64 < end)
                    {
                        if (!game.IsGameForegroundCached() || AutomationFrameHelper.IsF12Pressed()) return;
                        await Task.Delay(16, token);
                    }
                }
                finally { AutomationInputHelper.KeyUpSafe(owner, key); }
                await Task.Delay(450, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Log.Error(ex, "沿岸往返中断"); }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(owner);
            Log.Information("沿岸往返已停止");
        }
    }

    public async Task EmergencyStopAsync()
    {
        var previous = Interlocked.Exchange(ref _admission, new());
        var release = HardwareInputSimulator.RequestReleaseAll(Environment.TickCount64 + 450);
        await previous.CancelAsync();
        await _dispatcher.InvokeAsync(async () =>
        {
            CancelPatrol();
            vision.CancelMovementTest();
            vision.CancelPlayerLocate();
            var stops = _modules.Values.Concat([vision, rhythm, scanner, farm])
                .Where(service => service.IsRunning).Select(async service => await service.StopAsync()).ToArray();
            pickup.IsEnabled = false;
            dialogue.IsEnabled = false;
            capture.Stop();
            music.StopTimeline();
            await Task.WhenAll(stops);
        }, DispatcherPriority.Send).Task.Unwrap();
        await Task.WhenAll(release, _patrolTask);
        Log.Information("已请求停止全部任务并释放按键");
    }
}
