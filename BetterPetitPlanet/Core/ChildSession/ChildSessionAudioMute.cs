using System;
using System.Runtime.InteropServices;
using Serilog;

namespace BetterPetitPlanet.Core.ChildSession;

/// <summary>
/// Controls WASAPI mute state for the current process so toggling child-session mute
/// never requires disconnecting and reconnecting the RDP ActiveX session.
/// </summary>
internal static class ChildSessionAudioMute
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const uint ClsctxAll = 0x17;
    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public static void SetCurrentProcessMuted(bool muted)
    {
        int pid = Environment.ProcessId;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        object? managerObj = null;
        IAudioSessionEnumerator? sessionEnum = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
            if (type == null) return;
            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
            if (enumerator == null) return;
            if (enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out device) != 0 || device == null)
                return;

            var iid = IidAudioSessionManager2;
            if (device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out managerObj) != 0 || managerObj is not IAudioSessionManager2 manager)
                return;
            if (manager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum == null)
                return;
            if (sessionEnum.GetCount(out int count) != 0)
                return;

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    if (sessionEnum.GetSession(i, out control) != 0 || control == null) continue;
                    if (control is not IAudioSessionControl2 control2) continue;
                    if (control2.GetProcessId(out uint sessionPid) != 0 || sessionPid != (uint)pid) continue;
                    if (control is not ISimpleAudioVolume volume) continue;
                    if (volume.GetMute(out bool currentMute) == 0 && currentMute == muted) continue;
                    var context = Guid.Empty;
                    volume.SetMute(muted, ref context);
                }
                finally
                {
                    if (control != null) Marshal.ReleaseComObject(control);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "WASAPI 进程静音同步失败");
        }
        finally
        {
            if (sessionEnum != null) Marshal.ReleaseComObject(sessionEnum);
            if (managerObj != null) Marshal.ReleaseComObject(managerObj);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
        int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);
        int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        int GetCount(out int sessionCount);
        int GetSession(int sessionCount, out IAudioSessionControl? session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl { }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        int GetState(out int pRetVal);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        int GetGroupingParam(out Guid pRetVal);
        int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        int RegisterAudioSessionNotification(IntPtr newNotifications);
        int UnregisterAudioSessionNotification(IntPtr newNotifications);
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int GetProcessId(out uint pRetVal);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        int SetMasterVolume(float fLevel, ref Guid eventContext);
        int GetMasterVolume(out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
