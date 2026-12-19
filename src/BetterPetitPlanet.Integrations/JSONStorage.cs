using System.Diagnostics;
using System.Text.Json;

namespace BetterPetitPlanet.Integrations;

internal static class JSONStorage
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static T? Read<T>(string path, JsonSerializerOptions? options = null) where T : class
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(input, options ?? Options);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Integration.StateReadFailed ErrorType={0}", error.GetType().Name);
            return null;
        }
    }

    public static void Write<T>(string path, T state, JsonSerializerOptions? options = null)
    {
        var directory = new AppPathResolver(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(directory.BaseDirectory);
        string temporary = directory.AppPath($".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state, options ?? Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            DeleteTemporaryFile(temporary);
        }
    }

    public static void DeleteTemporaryFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Integration.CleanupFailed ErrorType={0}", error.GetType().Name);
        }
    }
}
