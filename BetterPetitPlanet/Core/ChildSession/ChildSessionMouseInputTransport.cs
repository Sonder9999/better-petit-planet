using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask;
using Vanara.PInvoke;

namespace BetterPetitPlanet.Core.ChildSession;

internal static class ChildSessionMouseInputTransport
{
    internal static string Pipe(uint id) => $"BPP.ChildMouseInput.{id}";

    internal static void Encode(Span<byte> frame, int x, int y)
    {
        BinaryPrimitives.WriteInt32LittleEndian(frame, x);
        BinaryPrimitives.WriteInt32LittleEndian(frame[4..], y);
    }

    internal static (int X, int Y) Decode(ReadOnlySpan<byte> frame) =>
        (BinaryPrimitives.ReadInt32LittleEndian(frame), BinaryPrimitives.ReadInt32LittleEndian(frame[4..]));

    internal static async Task HandshakeAsync(Stream pipe, string target, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(target);
        var size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
        await pipe.WriteAsync(size, token).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, token).ConfigureAwait(false);
        var reply = new byte[2];
        await pipe.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        if (reply[0] != 1) throw new InvalidDataException("分身游戏进程配置不匹配");
        if (reply[1] != 1) throw new InvalidOperationException("请先将游戏切到分身前台");
    }
}

internal sealed class ChildSessionMouseInputServer : IDisposable
{
    private readonly ChildPipeServer _server;
    private readonly uint _id;
    private readonly string _processName;
    private int _generation;
    public Task Completion => _server.Completion;

    public ChildSessionMouseInputServer(uint id, string processName)
    {
        _id = id;
        _processName = Path.GetFileNameWithoutExtension(processName);
        _server = new ChildPipeServer(ChildSessionMouseInputTransport.Pipe(id), 1, HandleAsync);
    }

    private async Task HandleAsync(Stream pipe, CancellationToken token)
    {
        var generation = Volatile.Read(ref _generation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(2000);
        var frame = new byte[8];
        await pipe.ReadExactlyAsync(frame.AsMemory(0, 4), timeout.Token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(frame);
        var name = new byte[length is > 0 and <= 1024 ? length : 0];
        await pipe.ReadExactlyAsync(name, timeout.Token);
        bool valid = name.Length > 0 && !string.IsNullOrWhiteSpace(_processName) &&
            string.Equals(Encoding.UTF8.GetString(name), _processName, StringComparison.OrdinalIgnoreCase);
        int pid = valid ? ForegroundPid() : 0;
        using var target = pid > 0 ? MatchGame(pid) : null;
        await pipe.WriteAsync(new byte[] { valid ? (byte)1 : (byte)0, target != null ? (byte)1 : (byte)0 }, timeout.Token);
        if (target == null) return;

        var response = new byte[5];
        while (!token.IsCancellationRequested)
        {
            timeout.CancelAfter(2000);
            await pipe.ReadExactlyAsync(frame, timeout.Token);
            var (x, y) = ChildSessionMouseInputTransport.Decode(frame);
            int error = 0;
            if (generation != Volatile.Read(ref _generation) || HardwareInputSimulator.IsClosing ||
                target.HasExited || ForegroundPid() != pid)
                response[0] = 3;
            else
            {
                if (x != 0 || y != 0)
                {
                    var input = new User32.INPUT
                    {
                        type = User32.INPUTTYPE.INPUT_MOUSE,
                        mi = new User32.MOUSEINPUT { dx = x, dy = y, dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_MOVE }
                    };
                    if (User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>()) != 1)
                    {
                        error = Marshal.GetLastWin32Error();
                        if (error == 0) error = -1;
                    }
                }
                response[0] = error == 0 ? (byte)1 : (byte)2;
            }
            BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(1), error);
            await pipe.WriteAsync(response, timeout.Token);
            if (response[0] != 1) return;
        }
    }

    private static int ForegroundPid()
    {
        User32.GetWindowThreadProcessId(User32.GetForegroundWindow(), out var pid);
        return (int)pid;
    }

    private System.Diagnostics.Process? MatchGame(int pid)
    {
        System.Diagnostics.Process? process = null;
        try
        {
            process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.SessionId == _id && process.ProcessName.Equals(_processName, StringComparison.OrdinalIgnoreCase))
                return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            Serilog.Log.Debug(ex, "分身前台进程不可用");
        }
        process?.Dispose();
        return null;
    }

    public void StopForwarding() => Interlocked.Increment(ref _generation);
    public void Dispose()
    {
        StopForwarding();
        _server.Dispose();
    }
}

internal sealed class ChildSessionMouseInputClient
{
    private int _x, _y;

    public void Move(int x, int y)
    {
        Interlocked.Add(ref _x, x);
        Interlocked.Add(ref _y, y);
    }

    public async Task RunAsync(uint id, string processName, Action capture, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", ChildSessionMouseInputTransport.Pipe(id),
            PipeDirection.InOut, ChildPipeServer.Options);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(1500);
        await pipe.ConnectAsync(1000, timeout.Token);
        await ChildSessionMouseInputTransport.HandshakeAsync(pipe, Path.GetFileNameWithoutExtension(processName), timeout.Token);
        token.ThrowIfCancellationRequested();
        capture();
        var frame = new byte[8];
        var reply = new byte[5];
        while (true)
        {
            await Task.Delay(8, token).ConfigureAwait(false);
            timeout.CancelAfter(500);
            int x = Interlocked.Exchange(ref _x, 0), y = Interlocked.Exchange(ref _y, 0);
            ChildSessionMouseInputTransport.Encode(frame, x, y);
            await pipe.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
            if (reply[0] == 2) throw new Win32Exception(BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(1)));
            if (reply[0] != 1) throw new InvalidOperationException("游戏已失焦或鼠标已停用");
        }
    }
}
