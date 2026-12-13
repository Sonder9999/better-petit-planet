using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace BetterPetitPlanet.Core.ChildSession;

internal sealed record ChildSessionEnvIssue(string Title, string Detail, string? Command = null);

internal static class ChildSessionEnvironmentCheck
{
    private const string TerminalServer = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string WindowsVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public static IReadOnlyList<ChildSessionEnvIssue> Collect()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            object? Read(string path, string name)
            {
                using var key = machine.OpenSubKey(path);
                return key?.GetValue(name);
            }

            return Evaluate(
                Read(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services", "fDenyTSConnections") as int?,
                Read(TerminalServer, "fDenyTSConnections") as int?,
                Read(WindowsVersion + @"\PasswordLess\Device", "DevicePasswordLessBuildVersion") as int?,
                Read(@"SYSTEM\CurrentControlSet\Services\TermService\Parameters", "ServiceDll") as string,
                Read(WindowsVersion, "EditionID") as string);
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return [new("预检失败", $"请检查注册表读取权限。{ex.Message}")];
        }
    }

    internal static IReadOnlyList<ChildSessionEnvIssue> Evaluate(int? policy, int? local, int? hello,
        string? serviceDll, string? edition)
    {
        var issues = new List<ChildSessionEnvIssue>();
        if (edition?.StartsWith("Core", StringComparison.OrdinalIgnoreCase) == true ||
            string.IsNullOrWhiteSpace(serviceDll))
            issues.Add(new("主机不可用", "家庭版或缺少远程桌面服务。请使用支持远程桌面主机的 Windows 10/11 专业版等版本。"));
        if ((policy ?? local) == 1)
        {
            issues.Add(policy.HasValue
                ? new("组策略限制", "在 gpedit.msc 的「计算机配置 → 管理模板 → Windows 组件 → 远程桌面服务 → 远程桌面会话主机 → 连接」中启用「允许用户通过使用远程桌面服务进行远程连接」，或联系管理员。")
                : new("远程未开", "本机已关闭远程桌面。可在「设置 → 系统 → 远程桌面」启用，或核对后以管理员身份运行复制的 PowerShell 命令。",
                    $@"Set-ItemProperty -Path 'HKLM:\{TerminalServer}' -Name fDenyTSConnections -Value 0"));
        }
        if (hello == 2)
            issues.Add(new("登录受限", "在「设置 → 帐户 → 登录选项」中检查「仅允许对此设备上的 Microsoft 帐户使用 Windows Hello 登录」。若需使用密码登录，请关闭此选项并重新登录。"));
        if (serviceDll?.Contains("rdpwrap.dll", StringComparison.OrdinalIgnoreCase) == true)
            issues.Add(new("服务冲突", "检测到 rdpwrap.dll，请卸载 RDP Wrapper 并恢复系统远程桌面服务后重试。"));
        return issues;
    }
}
