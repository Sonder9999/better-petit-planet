using System.Diagnostics;
using System.Globalization;

namespace BetterPetitPlanet.Integrations.Update;

public static class UpdateStartup
{
    public const string HealthArgument = "--update-health";
    public const string HealthParentArgument = "--update-parent-pid";

    private static string CurrentApplicationPath(AppPathResolver paths)
    {
        string nested = Path.Combine(paths.BaseDirectory, "app", "BetterPetitPlanet.App.exe");
        if (File.Exists(nested)) return nested;
        return paths.AppPath("BetterPetitPlanet.App.exe");
    }

    public static string ResolveUpdaterPath(AppPathResolver paths)
    {
        string uninstallExe = paths.AppPath(UninstallPlan.UninstallExe);
        if (File.Exists(uninstallExe)) return uninstallExe;
        return paths.AppPath(UninstallPlan.LegacyUpdaterExe);
    }

    /// <summary>
    /// Call from BetterPetitPlanet.App after startup checks pass and the UI is ready.
    /// Pass the application's startup arguments and its installation-root resolver.
    /// </summary>
    /// <remarks>
    /// A Schema v2 relaunch has 15 seconds to signal readiness using the supplied health token.
    /// During that relaunch, this method signals readiness before waiting asynchronously for the
    /// updater process to exit. It then activates Updater.new. Await completion before offering
    /// another update. On ordinary startup, it activates any pending updater immediately.
    /// </remarks>
    /// <returns>Whether a staged updater was activated.</returns>
    public static async Task<bool> CompleteStartupAsync(AppPathResolver paths, IReadOnlyList<string> arguments,
        CancellationToken ct = default)
    {
        if (MarkHealthy(paths, arguments))
        {
            if (!int.TryParse(ArgumentValue(arguments, HealthParentArgument), NumberStyles.None,
                CultureInfo.InvariantCulture, out int PID) || PID <= 0 || PID == Environment.ProcessId)
                return false;

            Process? parent;
            try { parent = Process.GetProcessById(PID); }
            catch (ArgumentException) { parent = null; }
            if (parent is not null)
                using (parent)
                    await parent.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        return await ActivatePendingUpdaterAsync(paths, ct).ConfigureAwait(false);
    }

    public static string ResolveApplicationPath(AppPathResolver paths)
    {
        string launcher = paths.AppPath(UninstallPlan.RootLauncherExe);
        if (File.Exists(launcher) && Directory.Exists(Path.Combine(paths.BaseDirectory, "app")))
            return launcher;
        string current = CurrentApplicationPath(paths);
        return File.Exists(current) ? current : launcher;
    }

    public static bool SupportsHealthHandshake(AppPathResolver paths) => File.Exists(CurrentApplicationPath(paths));

    /// <summary>Signals readiness only for a launch carrying a valid updater health token.</summary>
    public static bool MarkHealthy(AppPathResolver paths, IReadOnlyList<string> arguments)
    {
        if (!Guid.TryParseExact(ArgumentValue(arguments, HealthArgument), "N", out var id))
            return false;
        string file = HealthPath(paths, id);
        UpdateFilePaths.EnsureNoReparsePoints(file);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var marker = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete);
        return true;
    }

    public static async Task LaunchAndVerifyAsync(AppPathResolver paths, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        string marker = HealthPath(paths, id);
        using var process = Launch(paths, id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            while (!process.HasExited)
            {
                if (File.Exists(marker))
                    return;
                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token).ConfigureAwait(false);
            }
            throw new IOException("Update.UnhealthyStartup");
        }
        catch (Exception failure) when (failure is IOException or OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            throw new IOException("Update.UnhealthyStartup", failure);
        }
        finally
        {
            JSONStorage.DeleteTemporaryFile(marker);
        }
    }

    public static Process Launch(AppPathResolver paths, Guid? healthId = null)
    {
        string executable = ResolveApplicationPath(paths);
        UpdateFilePaths.EnsureNoReparsePoints(executable);
        var request = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = paths.BaseDirectory
        };
        if (healthId is Guid id)
        {
            request.ArgumentList.Add(HealthArgument);
            request.ArgumentList.Add(id.ToString("N"));
            request.ArgumentList.Add(HealthParentArgument);
            request.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        return Process.Start(request) ?? throw new IOException("Update.LaunchFailed");
    }

    /// <summary>Installs staged updater files transactionally after the old updater has exited.</summary>
    public static async Task<bool> ActivatePendingUpdaterAsync(AppPathResolver paths, CancellationToken ct = default)
    {
        new UpdateJournalStore(paths).RecoverBeforeRead();
        string pendingDirectory = paths.AppPath(UpdateFilePaths.PendingUpdaterDirectory);
        UpdateFilePaths.EnsureNoReparsePoints(pendingDirectory);
        if (!Directory.Exists(pendingDirectory))
            return false;

        var transaction = new UpdateTransaction(paths);
        using var gate = transaction.AcquireLock();
        transaction.Recover();
        if (!Directory.Exists(pendingDirectory))
            return false;

        var targets = new List<string>();
        try
        {
            Visit(pendingDirectory);
            if (targets.Count == 0)
                return false;
            await transaction.ApplyAsync(targets, null, ct).ConfigureAwait(false);
            Directory.Delete(pendingDirectory, recursive: true);
            return true;
        }
        finally
        {
            transaction.CleanIfComplete();
        }

        void Visit(string directory)
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                UpdateFilePaths.EnsureNoReparsePoints(path);
                if (Directory.Exists(path))
                {
                    Visit(path);
                    continue;
                }
                string relative = UpdateFilePaths.NormalizeRelative(Path.GetRelativePath(pendingDirectory, path));
                if (!UpdatePaths.IsUpdaterFile(relative) || UpdateFilePaths.IsProtected(relative))
                    throw new InvalidDataException("Update.InvalidUpdater");
                string target = transaction.Payload.AppPath(relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(path, target);
                targets.Add(relative);
            }
        }
    }

    private static string? ArgumentValue(IReadOnlyList<string> arguments, string name)
    {
        for (int i = 0; i + 1 < arguments.Count; i++)
            if (arguments[i] == name)
                return arguments[i + 1];
        return null;
    }

    private static string HealthPath(AppPathResolver paths, Guid id) => paths.UpdatePath($"health/{id:N}.ready");
}
