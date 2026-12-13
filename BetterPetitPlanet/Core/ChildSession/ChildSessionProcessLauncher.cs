using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.ChildSession;

internal sealed class ChildSessionProcessLauncher(IConfigService config)
{
    public Task LaunchAssistantAsync(uint id)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("无法读取助手路径");
        var arguments = AssistantArguments(id, path, Assembly.GetEntryAssembly()?.Location);
        return LaunchAsync(id, path, arguments, AppContext.BaseDirectory);
    }

    internal static string AssistantArguments(uint id, string path, string? dll)
    {
        var arguments = $"--child-session {id}";
        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(dll)) throw new FileNotFoundException("无法读取助手入口程序集");
            arguments = $"\"{dll}\" {arguments}";
        }
        return arguments;
    }

    public Task LaunchGameAsync(uint id)
    {
        var path = GamePath(config.Config.General);
        return LaunchAsync(id, path, "", Path.GetDirectoryName(path)!);
    }

    internal static string GamePath(GeneralConfig general)
    {
        string path = general.GameExecutablePath;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("请先在首页选择游戏程序");
        return Path.GetFullPath(path);
    }

    private async Task LaunchAsync(uint id, string path, string arguments, string directory)
    {
        // Save() is fire-and-forget. Wait for the same write gate and propagate failures.
        await config.SaveAsync().ConfigureAwait(false);
        await Task.Run(() => RunTask(id, path, arguments, directory)).ConfigureAwait(false);
    }

    private static void RunTask(uint id, string path, string arguments, string directory)
    {
        ChildSessionRuntime.Verify(id);
        using var identity = WindowsIdentity.GetCurrent();
        const int interactiveToken = 3, create = 2, useSessionId = 0x4;
        var name = $"BPP-ChildSession-{Guid.NewGuid():N}";
        var objects = new Stack<object>();
        dynamic Track(object obj)
        {
            objects.Push(obj);
            return obj;
        }

        dynamic? folder = null;
        bool registered = false;
        Exception? cleanupFailure = null;
        var stage = "连接计划任务服务";
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            dynamic scheduler = Track(Activator.CreateInstance(type)!);
            scheduler.Connect();
            folder = Track(scheduler.GetFolder("\\"));
            stage = "设置任务身份";
            dynamic definition = Track(scheduler.NewTask(0));
            dynamic principal = Track(definition.Principal);
            principal.UserId = identity.Name;
            principal.LogonType = interactiveToken;
            principal.RunLevel = 1;
            dynamic settings = Track(definition.Settings);
            settings.Enabled = true;
            settings.AllowDemandStart = true;
            settings.DisallowStartIfOnBatteries = false;
            settings.StopIfGoingOnBatteries = false;
            settings.ExecutionTimeLimit = "PT0S";
            stage = "设置启动程序";
            dynamic actions = Track(definition.Actions);
            dynamic action = Track(actions.Create(0));
            action.Path = path;
            action.Arguments = arguments;
            action.WorkingDirectory = directory;
            stage = "注册临时任务";
            dynamic task = Track(folder.RegisterTaskDefinition(name, definition, create,
                identity.Name, null, interactiveToken, null));
            registered = true;
            stage = "启动子会话程序";
            ChildSessionRuntime.Verify(id);
            object? running = task.RunEx(null, useSessionId, checked((int)id), null);
            Track(running ?? throw new InvalidOperationException("任务未返回运行实例"));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{stage}失败 (0x{ex.HResult:X8}) {ex.Message}", ex);
        }
        finally
        {
            if (registered)
            {
                try { folder!.DeleteTask(name, 0); }
                catch (Exception ex)
                {
                    cleanupFailure = ex;
                    Serilog.Log.Error(ex, "无法删除临时任务 {Name}", name);
                }
            }
            foreach (var obj in objects)
            {
                try { Marshal.FinalReleaseComObject(obj); }
                catch (Exception ex) { Serilog.Log.Warning(ex, "释放计划任务对象失败"); }
            }
        }
        if (cleanupFailure != null)
            throw new InvalidOperationException($"启动请求已发送，临时任务 {name} 删除失败。", cleanupFailure);
    }
}
