using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Integrations.Update;

namespace BetterPetitPlanet.Updater;

internal sealed class UpdaterRun(AppPathResolver target, UpdaterArguments arguments, InstallApplier installer)
{
    public bool ApplicationLaunched { get; private set; }

    public async Task<InstallResult?> ExecuteAsync(
        Func<CancellationToken, Task<FetchedManifest?>> check, Func<InstallOptions> readOptions,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        string executable = UpdateStartup.ResolveApplicationPath(target);
        bool hadApplication = File.Exists(executable);
        bool launch = arguments.LaunchAfterComplete && !arguments.HotDataOnly;
        bool previousExited = false;
        bool verifying = false;

        try
        {
            if (arguments.WaitPID > 0)
            {
                await WaitForExitAsync(arguments.WaitPID, ct);
                previousExited = true;
            }
            var release = await check(ct);
            if (release is null)
            {
                RelaunchPrevious();
                return null;
            }

            var options = readOptions() with
            {
                HotDataOnly = arguments.HotDataOnly,
                CurrentAppVersion = hadApplication ? FileVersionInfo.GetVersionInfo(executable).ProductVersion : null
            };
            Func<CancellationToken, Task>? verify = null;
            if (launch && release.Manifest.SchemaVersion >= 2)
                verify = async token =>
                {
                    if (!UpdateStartup.SupportsHealthHandshake(target))
                        return;
                    verifying = true;
                    await UpdateStartup.LaunchAndVerifyAsync(target, token).ConfigureAwait(false);
                    ApplicationLaunched = true;
                };

            var result = await Task.Run(() => installer.ApplyManifestAsync(release, options, progress, verify, ct), ct);
            if (launch && !ApplicationLaunched && File.Exists(UpdateStartup.ResolveApplicationPath(target)))
            {
                using var process = UpdateStartup.Launch(target);
                ApplicationLaunched = true;
            }
            return result;
        }
        catch (Exception error) when (error is not UpdateRollbackException)
        {
            RelaunchPrevious();
            throw;
        }

        void RelaunchPrevious()
        {
            if (!launch || !hadApplication || ApplicationLaunched || !(previousExited || verifying))
                return;
            try
            {
                using var previous = UpdateStartup.Launch(target);
                ApplicationLaunched = true;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or
                UnauthorizedAccessException or InvalidDataException)
            {
                Trace.TraceWarning("Updater.RestoreLaunchFailed ErrorType={0} ErrorCode={1}",
                    error.GetType().Name, error is Win32Exception native ? native.NativeErrorCode : error.HResult);
            }
        }
    }

    private static async Task WaitForExitAsync(int PID, CancellationToken ct)
    {
        Process process;
        try { process = Process.GetProcessById(PID); }
        catch (ArgumentException) { return; }
        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (process.HasExited) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("Updater.ExitTimeout");
            }
        }
    }
}
