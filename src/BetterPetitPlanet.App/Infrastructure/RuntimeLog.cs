using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Channels;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.App.Infrastructure;

// Never block an input lease on log I/O. Only structured module fields and Trace events are recorded.
public sealed class RuntimeLog : TraceListener, IAsyncDisposable
{
    private readonly IAutomationHost _host;
    private readonly IConfigService _config;
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task _writer;

    public RuntimeLog(AppPathResolver paths, IConfigService config, IAutomationHost host)
    {
        _host = host;
        _config = config;
        _writer = Task.Run(() => DrainAsync(paths.DataPath("logs")));
        Trace.Listeners.Add(this);
        host.StatusChanged += OnStatus;
        Record(AppLogLevel.Information, "Runtime.Started");
    }

    private void OnStatus(object? sender, ModuleStatus status)
    {
        var level = status.Code switch
        {
            ModuleStatusCode.Faulted => AppLogLevel.Error,
            ModuleStatusCode.EmergencyStopped => AppLogLevel.Warning,
            ModuleStatusCode.InputAccepted or ModuleStatusCode.InputDenied or ModuleStatusCode.GuardOperation => AppLogLevel.Debug,
            _ => status.IsActive ? AppLogLevel.Verbose : AppLogLevel.Information
        };
        if (level < DiagnosticPolicy.MinimumLevel(_config.Config.General)) return;
        Enqueue(level, $"Module={status.ModuleId} Code={status.Code} Reason={status.Parameters.Reason} Error={status.Parameters.ErrorType}");
    }

    public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? message)
    {
        Record(type switch
        {
            TraceEventType.Critical => AppLogLevel.Fatal,
            TraceEventType.Error => AppLogLevel.Error,
            TraceEventType.Warning => AppLogLevel.Warning,
            TraceEventType.Information => AppLogLevel.Information,
            _ => AppLogLevel.Verbose
        }, message);
    }

    public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id,
        string? format, params object?[]? args)
    {
        // Do not persist exception bodies, paths or stacks passed as trace arguments.
        if (args is not null)
            args = args.Select(a => a is Exception ex ? ex.GetType().Name : a).ToArray();
        TraceEvent(cache, source, type, id, args is null ? format : string.Format(CultureInfo.InvariantCulture, format ?? "", args));
    }

    public override void Write(string? message) => Record(AppLogLevel.Debug, message);
    public override void WriteLine(string? message) => Write(message);

    private void Record(AppLogLevel level, string? message)
    {
        if (message is not null && level >= DiagnosticPolicy.MinimumLevel(_config.Config.General)) Enqueue(level, message);
    }

    private void Enqueue(AppLogLevel level, string message) =>
        _queue.Writer.TryWrite($"{DateTimeOffset.Now:O} [{level}] {message.ReplaceLineEndings(" ")}");

    private async Task DrainAsync(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, $"runtime-{DateTime.UtcNow:yyyyMMddTHHmmssfff}-{Environment.ProcessId}.log");
            await using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, true);
            await using var output = new StreamWriter(stream);
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out string? entry))
                    await output.WriteLineAsync(entry).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _host.StatusChanged -= OnStatus;
        Trace.Listeners.Remove(this);
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
        Dispose();
    }
}
