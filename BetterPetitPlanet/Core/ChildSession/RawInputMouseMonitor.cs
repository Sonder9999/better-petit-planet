using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace BetterPetitPlanet.Core.ChildSession;

// Register only while the user is controlling the foreground RDP window.
internal sealed class RawInputMouseMonitor : IDisposable
{
    private readonly HwndSource _source;
    private readonly Action<int, int> _move;

    public RawInputMouseMonitor(HwndSource source, Action<int, int> move)
    {
        _source = source;
        _move = move;
        _source.AddHook(OnMessage);
        if (!RegisterRawInputDevices([new(1, 2, 0, source.Handle)], 1, (uint)Marshal.SizeOf<Device>()))
        {
            var error = Marshal.GetLastWin32Error();
            _source.RemoveHook(OnMessage);
            throw new Win32Exception(error);
        }
    }

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x00FF) return 0;
        uint size = (uint)Marshal.SizeOf<MousePacket>();
        if (GetRawInputData(lParam, 0x10000003, out var packet, ref size, (uint)Marshal.SizeOf<Header>()) ==
            Marshal.SizeOf<MousePacket>() && packet.Header.Type == 0 && (packet.Flags & 1) == 0)
            _move(packet.X, packet.Y);
        return 0;
    }

    public void Dispose()
    {
        if (!RegisterRawInputDevices([new(1, 2, 1, 0)], 1, (uint)Marshal.SizeOf<Device>()))
            Serilog.Log.Warning("注销原始鼠标输入失败 (Win32={Code})", Marshal.GetLastWin32Error());
        _source.RemoveHook(OnMessage);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Device(ushort Page, ushort Usage, uint Flags, nint Target);
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Type, Size;
        public nint Device, WParam;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MousePacket
    {
        public Header Header;
        public ushort Flags;
        public uint Buttons, RawButtons;
        public int X, Y;
        public uint Extra;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices([In] Device[] devices, uint count, uint size);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(nint handle, uint command, out MousePacket packet, ref uint size, uint headerSize);
}
