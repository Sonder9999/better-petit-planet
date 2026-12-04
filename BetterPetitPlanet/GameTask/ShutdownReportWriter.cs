using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask;

public interface IShutdownReportWriter
{
    Task WriteAsync(ShutdownReport report, long deadlineMs);
}

/// <summary>Independent diagnostic evidence. Reports are never input replay instructions.</summary>
public sealed class ShutdownReportWriter(string directory) : IShutdownReportWriter
{
    public static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new DiagnosticPointerConverter());
        options.Converters.Add(new DiagnosticUnsignedPointerConverter());
        return options;
    }

    private sealed class DiagnosticPointerConverter : JsonConverter<IntPtr>
    {
        public override IntPtr Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Diagnostic input reports are never deserialized for replay.");
        public override void Write(Utf8JsonWriter writer, IntPtr value, JsonSerializerOptions options) =>
            writer.WriteStringValue("0x" + value.ToInt64().ToString("X"));
    }

    private sealed class DiagnosticUnsignedPointerConverter : JsonConverter<UIntPtr>
    {
        public override UIntPtr Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Diagnostic input reports are never deserialized for replay.");
        public override void Write(Utf8JsonWriter writer, UIntPtr value, JsonSerializerOptions options) =>
            writer.WriteStringValue("0x" + value.ToUInt64().ToString("X"));
    }

    public async Task WriteAsync(ShutdownReport report, long deadlineMs)
    {
        long remaining = deadlineMs - Environment.TickCount64;
        if (remaining <= 0) throw new TimeoutException("PersistenceFailed: report deadline elapsed before writing.");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(remaining));
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, "input-shutdown-" + report.RunId.ToString("N") + ".json");
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, report, CreateJsonOptions(), cancellation.Token).ConfigureAwait(false);
                await stream.FlushAsync(cancellation.Token).ConfigureAwait(false);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }
}
