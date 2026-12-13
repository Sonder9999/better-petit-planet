using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Serilog;

namespace BetterPetitPlanet.Core.ChildSession;

internal static class ChildSessionProcessCleaner
{
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "dwm",
        "csrss",
        "winlogon",
        "sihost",
        "svchost",
        "ctfmon",
        "ChsIME",
        "taskhostw",
        "RuntimeBroker",
        "ShellHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "ApplicationFrameHost",
        "TextInputHost",
        "TabTip",
        "rdpclip",
        "rdpinit",
        "userinit",
        "fontdrvhost",
        "conhost",
        "dllhost",
        "smartscreen",
        "TSTheme",
        "SecurityHealthSystray",
        "NVDisplay.Container",
        "nvcontainer",
        "RtkAudUService64",
        "BetterPetitPlanet",
        "dotnet"
    };

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    public static async Task RunStartupCleanupAsync(uint childSessionId, string? gameProcessName, CancellationToken token)
    {
        if (childSessionId == 0) return;

        var startupNames = CollectCurrentUserStartupProcessNames();
        if (startupNames.Count == 0) return;

        int[] delaysMs = [500, 4000, 10000];
        var cleaned = new List<string>();
        foreach (int delay in delaysMs)
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            uint consoleSessionId = WTSGetActiveConsoleSessionId();
            if (consoleSessionId == childSessionId) return;

            cleaned.Clear();
            SweepOnce(childSessionId, consoleSessionId, gameProcessName, startupNames, cleaned);
            if (cleaned.Count > 0)
            {
                Log.Information("分身会话 {SessionId} 已清理 {Count} 个多余自启进程: {Names}",
                    childSessionId, cleaned.Count, string.Join(", ", cleaned));
            }
        }
    }

    private static void SweepOnce(
        uint childSessionId,
        uint consoleSessionId,
        string? gameProcessName,
        ISet<string> startupNames,
        List<string> cleaned)
    {
        int currentPid = Environment.ProcessId;
        System.Diagnostics.Process[] processes;
        try
        {
            processes = System.Diagnostics.Process.GetProcesses();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "枚举分身会话进程失败");
            return;
        }

        foreach (var proc in processes)
        {
            try
            {
                if (!ShouldCleanProcess(
                        proc.ProcessName,
                        proc.Id,
                        proc.SessionId,
                        childSessionId,
                        consoleSessionId,
                        currentPid,
                        gameProcessName,
                        startupNames))
                {
                    continue;
                }

                if (proc.HasExited) continue;

                try
                {
                    proc.Kill(entireProcessTree: false);
                    cleaned.Add($"{proc.ProcessName}({proc.Id})");
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "结束分身自启进程失败: {Name}({Pid})", proc.ProcessName, proc.Id);
                }
            }
            catch
            {
                // Process may have exited or denied access between enumeration and inspection.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    internal static HashSet<string> CollectCurrentUserStartupProcessNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            if (runKey != null)
            {
                foreach (var valueName in runKey.GetValueNames())
                {
                    if (runKey.GetValue(valueName) is string cmd)
                    {
                        var exe = ExtractExecutableName(cmd);
                        if (!string.IsNullOrWhiteSpace(exe)) names.Add(exe);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "读取 HKCU Run 启动项失败");
        }

        try
        {
            string startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (!string.IsNullOrWhiteSpace(startupFolder) && Directory.Exists(startupFolder))
            {
                foreach (var file in Directory.EnumerateFiles(startupFolder))
                {
                    var ext = Path.GetExtension(file);
                    if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = Path.GetFileNameWithoutExtension(file);
                        if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "读取用户启动文件夹失败");
        }

        return names;
    }

    internal static string? ExtractExecutableName(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        string trimmed = commandLine.Trim();
        string token;

        if (trimmed[0] == '"')
        {
            int endQuote = trimmed.IndexOf('"', 1);
            token = endQuote > 1 ? trimmed[1..endQuote] : trimmed[1..];
        }
        else
        {
            int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx >= 0)
            {
                token = trimmed[..(exeIdx + 4)];
            }
            else
            {
                int spaceIdx = trimmed.IndexOf(' ');
                token = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
            }
        }

        token = token.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(token)) return null;

        try
        {
            string ext = Path.GetExtension(token);
            if (!string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase)) return null;
            string name = Path.GetFileNameWithoutExtension(token);
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
        }
    }

    internal static bool ShouldCleanProcess(
        string processName,
        int processId,
        int processSessionId,
        uint childSessionId,
        uint activeConsoleSessionId,
        int currentProcessId,
        string? gameProcessName,
        ISet<string> startupNames)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        if (childSessionId == 0 || childSessionId == activeConsoleSessionId) return false;
        if (processSessionId <= 0 || (uint)processSessionId != childSessionId) return false;
        if (processId == currentProcessId) return false;
        if (ProtectedProcesses.Contains(processName)) return false;

        if (!string.IsNullOrWhiteSpace(gameProcessName))
        {
            string normalizedGame = Path.GetFileNameWithoutExtension(gameProcessName.Trim());
            if (string.Equals(processName, normalizedGame, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return startupNames.Contains(processName);
    }
}
