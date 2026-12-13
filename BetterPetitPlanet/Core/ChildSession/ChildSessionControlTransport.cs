using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace BetterPetitPlanet.Core.ChildSession;

internal sealed record ChildControlRequest(string Command, string? ModuleId = null, long LastLogSequence = 0);
internal sealed record ChildControlLog(long Sequence, string Message);
internal sealed record ChildControlResponse(uint SessionId, bool Succeeded, string? Error,
    bool GameRunning, bool Capturing, string[] Modules, ChildControlLog[] Logs, int ProcessId = 0)
{
    public static ChildControlResponse Failure(uint id, string error) => new(id, false, error, false, false, [], []);
}

internal sealed class ChildSessionLog : ILogEventSink
{
    private readonly Queue<ChildControlLog> _entries = new();
    private long _sequence = DateTime.UtcNow.Ticks;

    public void Emit(LogEvent entry)
    {
        if (entry.Level < LogEventLevel.Information) return;
        var message = entry.RenderMessage();
        lock (_entries)
        {
            if (_entries.Count == 80) _entries.Dequeue();
            _entries.Enqueue(new(++_sequence, $"{entry.Timestamp:HH:mm:ss} {message}"));
        }
    }

    public ChildControlLog[] Since(long after)
    {
        lock (_entries) return _entries.Where(x => x.Sequence > after).ToArray();
    }
}

// Keep a listener available for F12 while another client is waiting on a module.
internal sealed class ChildPipeServer : IDisposable
{
    internal const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly CancellationTokenSource _stop = new();
    public Task Completion { get; }

    public ChildPipeServer(string name, int count, Func<Stream, CancellationToken, Task> handle)
    {
        var token = _stop.Token;
        Completion = Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, count,
                        PipeTransmissionMode.Byte, Options);
                    await pipe.WaitForConnectionAsync(token);
                    await handle(pipe, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (EndOfStreamException) { /* Peer disconnected. */ }
                catch (Exception ex)
                {
                    Log.Debug(ex, "分身管道 {Pipe} 连接中断", name);
                    await Task.Delay(100);
                }
            }
        })));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _ = Completion.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}

internal sealed class ChildSessionControlServer : IDisposable
{
    private readonly ChildPipeServer _server;
    public Task Completion => _server.Completion;

    public ChildSessionControlServer(uint id, Func<ChildControlRequest, CancellationToken, Task<ChildControlResponse>> handle,
        Action? shutdown = null)
    {
        _server = new ChildPipeServer($"BPP.ChildControl.{id}", 3, async (pipe, token) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
            var line = await reader.ReadLineAsync(timeout.Token);
            if (line == null) return;

            ChildControlResponse result;
            ChildControlRequest? request = null;
            try
            {
                request = JsonSerializer.Deserialize<ChildControlRequest>(line);
                result = request?.Command switch
                {
                    "ping" or "get_state" or "start_module" or "stop_module" or "stop_all" or
                        "launch_game" or "shutdown" => await handle(request, timeout.Token),
                    _ => ChildControlResponse.Failure(id, "未知控制指令")
                };
            }
            catch (JsonException) { result = ChildControlResponse.Failure(id, "控制请求格式无效"); }
            catch (Exception ex)
            {
                Log.Warning(ex, "分身控制失败");
                result = ChildControlResponse.Failure(id, ex.Message);
            }

            try { await WriteAsync(pipe, result, timeout.Token); }
            finally
            {
                if (request?.Command == "shutdown" && result.Succeeded) shutdown?.Invoke();
            }
        });
    }

    internal static ValueTask WriteAsync<T>(Stream stream, T value, CancellationToken token) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value) + "\n"), token);

    public void Dispose() => _server.Dispose();
}

internal static class ChildSessionControlClient
{
    public static async Task<ChildControlResponse> SendAsync(uint id, ChildControlRequest request,
        CancellationToken token = default, int timeoutMs = 5000)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutMs);
        using var pipe = new NamedPipeClientStream(".", $"BPP.ChildControl.{id}", PipeDirection.InOut, ChildPipeServer.Options);
        await pipe.ConnectAsync(Math.Min(1000, timeoutMs), timeout.Token).ConfigureAwait(false);
        await ChildSessionControlServer.WriteAsync(pipe, request, timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
        var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
        var result = line == null ? null : JsonSerializer.Deserialize<ChildControlResponse>(line);
        if (result == null || result.SessionId != id) throw new InvalidDataException("分身控制响应与目标会话不符");
        return result;
    }
}
