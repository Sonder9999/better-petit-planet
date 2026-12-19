using System.Diagnostics;
using System.Text.Json;

namespace BetterPetitPlanet.Integrations.Update;

internal sealed class UpdateTransaction
{
    private readonly AppPathResolver _install;
    private readonly UpdateJournalStore _journal;
    private readonly AppPathResolver _payload;
    private readonly AppPathResolver _backups;
    private readonly AppPathResolver _stagedData;

    public UpdateTransaction(AppPathResolver install)
    {
        _install = install;
        _journal = new(install);
        _payload = new(_journal.Workspace.AppPath("payload"));
        _backups = new(_journal.Workspace.AppPath("rollback"));
        _stagedData = new(_journal.Workspace.AppPath("data-pack"));
    }

    public AppPathResolver Payload => _payload;

    public FileStream AcquireLock() => _journal.AcquireLock();

    public void Recover()
    {
        try { _journal.Recover(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            throw new UpdateRollbackException(error);
        }
    }

    public async Task<Guid> StageDataPackAsync(Guid? previousGeneration, IReadOnlyList<string> targets, CancellationToken ct)
    {
        if (previousGeneration is Guid previous)
        {
            string directory = _install.DataPackDirectory(previous);
            UpdateFilePaths.EnsureNoReparsePoints(directory);
            if (Directory.Exists(directory))
                await CopyGenerationAsync(new(directory), ct).ConfigureAwait(false);
        }

        foreach (var relative in targets)
        {
            ct.ThrowIfCancellationRequested();
            string destination = _stagedData.AppPath(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(_payload.AppPath(relative), destination, overwrite: true);
        }
        return Guid.NewGuid();
    }

    private async Task CopyGenerationAsync(AppPathResolver previous, CancellationToken ct)
    {
        async Task CopyDirectoryAsync(string directory)
        {
            UpdateFilePaths.EnsureNoReparsePoints(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                UpdateFilePaths.EnsureNoReparsePoints(path);
                if (Directory.Exists(path))
                {
                    await CopyDirectoryAsync(path).ConfigureAwait(false);
                    continue;
                }
                string target = _stagedData.AppPath(Path.GetRelativePath(previous.BaseDirectory, path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await CopyAsync(path, target, ct).ConfigureAwait(false);
            }
        }

        await CopyDirectoryAsync(previous.BaseDirectory).ConfigureAwait(false);
    }

    public async Task ApplyAsync(IReadOnlyCollection<string> targets, Func<CancellationToken, Task>? verify,
        CancellationToken ct, Guid? newGeneration = null)
    {
        var journal = await SnapshotAsync(targets, newGeneration, ct).ConfigureAwait(false);
        JSONStorage.Write(_journal.JournalPath, journal);

        try
        {
            if (newGeneration is Guid generation)
            {
                string directory = _install.DataPackDirectory(generation);
                UpdateFilePaths.EnsureNoReparsePoints(directory);
                Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
                Directory.Move(_stagedData.BaseDirectory, directory);
            }

            foreach (var file in journal.Files)
            {
                ct.ThrowIfCancellationRequested();
                var destination = _install.AppPath(file.RelativePath);
                UpdateFilePaths.EnsureNoReparsePoints(destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(_payload.AppPath(file.RelativePath), destination, overwrite: file.HadOriginal);
            }

            if (verify is not null)
                await verify(ct).ConfigureAwait(false);
            File.Delete(_journal.JournalPath);
        }
        catch (Exception applyError)
        {
            try
            {
                _journal.Rollback(journal);
            }
            catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new UpdateRollbackException(new AggregateException(applyError, rollbackError));
            }
            throw;
        }
    }

    private async Task<UpdateJournal> SnapshotAsync(IReadOnlyCollection<string> targets, Guid? newGeneration, CancellationToken ct)
    {
        var files = new List<UpdateJournal.FileBackup>(targets.Count);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string relative in targets)
        {
            ct.ThrowIfCancellationRequested();
            string destination = _install.AppPath(relative);
            UpdateFilePaths.EnsureNoReparsePoints(destination);
            var attributes = UpdateFilePaths.GetAttributes(destination);
            if (attributes?.HasFlag(FileAttributes.Directory) == true)
                throw new IOException("Update.InstallPathConflict");

            string parent = Path.GetDirectoryName(destination)!;
            while (!Directory.Exists(parent))
            {
                if (File.Exists(parent))
                    throw new IOException("Update.InstallPathConflict");
                directories.Add(Path.GetRelativePath(_install.BaseDirectory, parent).Replace('\\', '/'));
                parent = Path.GetDirectoryName(parent)!;
            }

            bool exists = attributes.HasValue;
            if (exists)
            {
                string backup = _backups.AppPath(relative);
                UpdateFilePaths.EnsureNoReparsePoints(backup);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                await CopyAsync(destination, backup, ct).ConfigureAwait(false);
            }
            files.Add(new(relative, exists));
        }
        return new(files, directories.OrderByDescending(path => path.Length).ToArray(), newGeneration);
    }

    private static async Task CopyAsync(string source, string target, CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    public void CleanIfComplete()
    {
        if (File.Exists(_journal.JournalPath))
            return;
        try { _journal.Clear(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Trace.TraceWarning("Update.CleanupFailed ErrorType={0}", error.GetType().Name);
        }
    }
}

public sealed class UpdateRollbackException(Exception inner) : IOException("Update.RollbackFailed", inner);
