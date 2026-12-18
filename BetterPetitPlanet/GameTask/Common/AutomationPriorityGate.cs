using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>Renews the shared scene lease while navigation owns a multi-stop fishing session.</summary>
public sealed class AutomationPriorityGate(AutomationSceneCoordinator? scenes, string sceneId)
{
    public async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed()) throw new OperationCanceledException("F12", ct);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (scenes is not null && !scenes.TryAcquireTriggerLease(sceneId, ttlMs: 1500))
        {
            if (AutomationFrameHelper.IsF12Pressed()) throw new OperationCanceledException("F12", ct);
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        Task renew = RenewAsync(linked);
        try { await action(linked.Token).ConfigureAwait(false); }
        finally
        {
            try
            {
                linked.Cancel();
                await renew.ConfigureAwait(false);
            }
            finally { scenes?.ReleaseTriggerLease(sceneId); }
        }
    }

    private async Task RenewAsync(CancellationTokenSource linked)
    {
        try
        {
            while (!linked.IsCancellationRequested)
            {
                await Task.Delay(200, linked.Token).ConfigureAwait(false);
                if (AutomationFrameHelper.IsF12Pressed()) linked.Cancel();
                if (scenes is not null && !scenes.TryAcquireTriggerLease(sceneId, ttlMs: 1500))
                    linked.Cancel();
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
    }
}
