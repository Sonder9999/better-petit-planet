using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterPetitPlanet.Core;

internal sealed record UpdateJournal(IReadOnlyList<UpdateJournal.FileBackup> Files,
    IReadOnlyList<string> CreatedDirectories, Guid? DataPackGeneration = null)
{
    internal sealed record FileBackup(string RelativePath, bool HadOriginal);
}

internal sealed class UpdateJournalStore(AppPathResolver paths)
{
    private static readonly JsonSerializerOptions JSONOptions = new(JsonSerializerDefaults.Web);

    public AppPathResolver Workspace { get; } = new(paths.UpdatePath("transaction"));
    public string JournalPath => paths.UpdatePath(UpdateFilePaths.PendingJournal);

    public FileStream AcquireLock()
    {
        string gate = paths.UpdatePath("apply.lock");
        UpdateFilePaths.EnsureNoReparsePoints(gate);
        Directory.CreateDirectory(Path.GetDirectoryName(gate)!);
        return new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void RecoverBeforeRead()
    {
        if (!File.Exists(JournalPath))
            return;

        SerializeRecovery(() =>
        {
            if (!File.Exists(JournalPath))
                return;
            // An active updater can publish a complete generation, including during startup
            // verification. Only an abandoned journal needs recovery on the reader's thread.
            using var gate = TryAcquireLock();
            if (gate is not null)
                RecoverCore();
        });
    }

    public void Recover() => SerializeRecovery(RecoverCore);

    public void Rollback(UpdateJournal journal) => SerializeRecovery(() => Restore(journal));

    public void Clear()
    {
        string directory = Workspace.BaseDirectory;
        UpdateFilePaths.EnsureNoReparsePoints(directory);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private FileStream? TryAcquireLock()
    {
        try { return AcquireLock(); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private void RecoverCore()
    {
        UpdateFilePaths.EnsureNoReparsePoints(JournalPath);
        if (File.Exists(JournalPath))
        {
            UpdateJournal journal;
            using (var stream = File.OpenRead(JournalPath))
                journal = JsonSerializer.Deserialize<UpdateJournal>(stream, JSONOptions)
                    ?? throw new InvalidDataException("Update.RollbackFailed");
            Restore(journal);
        }
        Clear();
    }

    private void Restore(UpdateJournal journal)
    {
        var payload = new AppPathResolver(Workspace.AppPath("payload"));
        var backups = new AppPathResolver(Workspace.AppPath("rollback"));
        // The state file is moved last. Once moved, readers may hold a snapshot of this generation.
        bool unpublished = File.Exists(payload.InstalledStateFilePath);
        foreach (var file in journal.Files.Reverse())
        {
            string relative = UpdateFilePaths.NormalizeRelative(file.RelativePath);
            if (UpdateFilePaths.IsProtected(relative) &&
                !relative.Equals(AppPathResolver.InstalledStateRelativePath, StringComparison.OrdinalIgnoreCase) &&
                !UpdateFilePaths.Under(relative, UpdateFilePaths.PendingUpdaterDirectory))
                throw new InvalidDataException("Update.RollbackFailed");

            // A successful same-volume move consumes the staged file.
            if (File.Exists(payload.AppPath(relative)))
                continue;

            string destination = paths.AppPath(relative);
            UpdateFilePaths.EnsureNoReparsePoints(destination);
            if (!file.HadOriginal)
            {
                File.Delete(destination);
                continue;
            }

            string backup = backups.AppPath(relative);
            UpdateFilePaths.EnsureNoReparsePoints(backup);
            string restored = Workspace.AppPath($"{Guid.NewGuid():N}.restore");
            File.Copy(backup, restored);
            File.Move(restored, destination, overwrite: true);
        }

        if (unpublished && journal.DataPackGeneration is Guid generation)
        {
            string directory = paths.DataPackDirectory(generation);
            UpdateFilePaths.EnsureNoReparsePoints(directory);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        foreach (string relative in journal.CreatedDirectories)
        {
            string directory = paths.AppPath(UpdateFilePaths.NormalizeRelative(relative));
            UpdateFilePaths.EnsureNoReparsePoints(directory);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        File.Delete(JournalPath);
    }

    private void SerializeRecovery(Action recover)
    {
        // Readers queue behind recovery, never behind downloads or the startup health check.
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.BaseDirectory.ToUpperInvariant())));
        using var mutex = new Mutex(false, $@"Global\BetterPetitPlanet.UpdateRecovery.{name}");
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try { recover(); }
        finally { mutex.ReleaseMutex(); }
    }
}
