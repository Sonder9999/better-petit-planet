using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace BetterPetitPlanet.Core.ChildSession;

internal enum ChildSessionRole { Host, Child }

internal static class ChildSessionRuntime
{
    internal static uint? NormalizeChildSessionId(uint id) => id is 0 or uint.MaxValue ? null : id;
    internal static bool IsSessionUnavailableError(int code) => code is 2 or 7022 or 1168;

    public static void EnsureEnabled()
    {
        if (!WTSIsChildSessionsEnabled(out var enabled)) throw Error("查询子会话失败");
        if (enabled) return;
        if (!WTSEnableChildSessions(true)) throw Error("启用子会话失败");
        if (!WTSIsChildSessionsEnabled(out enabled) || !enabled) throw Error("子会话未启用");
    }

    public static uint? GetChildSessionId(bool includeDisconnected = false)
    {
        if (!WTSGetChildSessionId(out var id)) return CheckMissing();
        if (NormalizeChildSessionId(id) == null) return null;
        const int wtsConnectState = 8;
        if (!WTSQuerySessionInformation(0, id, wtsConnectState, out var buffer, out var length))
            return CheckMissing();
        try
        {
            if (buffer == 0 || length < sizeof(int)) throw new InvalidDataException("子会话状态无效");
            int state = Marshal.ReadInt32(buffer);
            // Only an active or connected desktop may receive new processes.
            return state is 0 or 1 || (includeDisconnected && state == 4) ? id : null;
        }
        finally { WTSFreeMemory(buffer); }
    }

    private static uint? CheckMissing()
    {
        int code = Marshal.GetLastWin32Error();
        if (code == 0 || IsSessionUnavailableError(code)) return null;
        throw new Win32Exception(code, $"查询子会话失败 (Win32={code})");
    }

    public static void Verify(uint expected, bool includeDisconnected = false)
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        if (current.SessionId == expected || GetChildSessionId(includeDisconnected) != expected)
            throw new InvalidOperationException($"目标会话 {expected} 已变化，操作取消。");
    }

    public static Task LogoffAndWaitAsync(uint id) => Task.Run(() =>
    {
        Verify(id, includeDisconnected: true);
        if (!WTSLogoffSession(0, id, true)) throw Error("注销分身失败");
    }).WaitAsync(TimeSpan.FromSeconds(30));

    public static int GetConfiguredRdpPort()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp");
            if (key?.GetValue("PortNumber") is int port and > 0 and <= 65535) return port;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Serilog.Log.Warning(ex, "读取 RDP 端口失败，使用默认端口");
        }
        return 3389;
    }

    private static Win32Exception Error(string message)
    {
        int code = Marshal.GetLastWin32Error();
        return new Win32Exception(code, $"{message} (Win32={code})");
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSIsChildSessionsEnabled(out bool enabled);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnableChildSessions(bool enabled);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSGetChildSessionId(out uint sessionId);
    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformation(nint server, uint id, int info, out nint buffer, out uint length);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint buffer);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSLogoffSession(nint server, uint id, bool wait);
}
