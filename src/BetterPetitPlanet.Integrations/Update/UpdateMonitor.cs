using System.Diagnostics;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Integrations.Update;

public sealed record UpdateNotification(
    UpdateCheckStatus Status, ReleaseManifest? Manifest, bool ShowAppUpdate,
    IReadOnlyList<ReleaseNotice> Notices, bool DataPackApplied, string? LocalizationKey);

public sealed class UpdateMonitor(AppPathResolver paths, IConfigService config, ManifestClient manifests,
    InstallApplier installer, TimeProvider clock)
{
    private readonly string _stateFile = paths.StatePath("update-state.json");
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);

    public event Action? DataPackApplied;

    public void SkipVersion(string channel, string version) =>
        EditState(state => state.SkippedVersions[channel.ToLowerInvariant()] = version);

    public void DismissNotice(string id) => EditState(state => state.DismissedNoticeIds.Add(id));

    public async Task RunAsync(string currentVersion, IProgress<UpdateNotification> notifications, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(8), clock, ct).ConfigureAwait(false);
        while (config.Config.Update.BackgroundChecksEnabled)
        {
            notifications.Report(await CheckAsync(currentVersion, ct).ConfigureAwait(false));
            double hours = config.Config.Update.CheckIntervalHours;
            hours = double.IsFinite(hours) ? Math.Clamp(hours, 1.0 / 60, 168) : 6;
            await Task.Delay(TimeSpan.FromHours(hours), clock, ct).ConfigureAwait(false);
        }
    }

    public async Task<UpdateNotification> CheckAsync(string currentVersion, CancellationToken ct = default)
    {
        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = config.Config.Update;
            var result = await manifests.CheckForUpdateAsync(currentVersion, settings.ManifestSource, settings.Channel,
                settings.UseMirrors, settings.CustomMirror, ct).ConfigureAwait(false);
            if (result.Release is not { } release)
                return new(result.Status, null, false, [], false, result.LocalizationKey);

            var manifest = release.Manifest;
            NoticeState state;
            lock (_stateGate)
                state = ReadState();
            bool visibleUpdate = result.Status == UpdateCheckStatus.UpdateAvailable && (manifest.Mandatory ||
                !state.SkippedVersions.TryGetValue(manifest.Channel, out string? version) ||
                SemanticVersionComparer.Compare(manifest.Version, version) != 0);
            var notices = manifest.Notices.Where(notice =>
                !state.DismissedNoticeIds.Contains(notice.Id) && notice.AppliesTo(currentVersion, clock.GetUtcNow())).ToArray();

            bool applied = false;
            string? key = null;
            if (settings.AutoApplyDataPack && manifest.Packages.DataPack is not null)
            {
                try
                {
                    var installed = await installer.ApplyManifestAsync(release, new(HotDataOnly: true,
                        UseMirrors: settings.UseMirrors, CustomMirror: settings.CustomMirror,
                        CurrentAppVersion: currentVersion), cancellationToken: ct).ConfigureAwait(false);
                    applied = installed.AppliedPackages.Contains(PackageKind.DataPack);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Trace.TraceWarning("Update.HotDataFailed ErrorType={0}", error.GetType().Name);
                    key = "Update.HotDataFailed";
                }
            }
            if (applied)
                DataPackApplied?.Invoke();
            return new(result.Status, manifest, visibleUpdate, notices, applied, key);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    private NoticeState ReadState() => JSONStorage.Read<NoticeState>(_stateFile) ?? new();

    private void EditState(Action<NoticeState> edit)
    {
        lock (_stateGate)
        {
            var state = ReadState();
            edit(state);
            JSONStorage.Write(_stateFile, state);
        }
    }

    private sealed record NoticeState
    {
        public Dictionary<string, string> SkippedVersions { get; init; } = [];
        public HashSet<string> DismissedNoticeIds { get; init; } = [];
    }
}
