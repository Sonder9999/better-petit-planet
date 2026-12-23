using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

internal sealed class RouteDisplacedException() : InvalidOperationException("Position changed after anchor");

public sealed partial class RouteExecutor
{
    internal double? ReplanDriftCells { get; set; }
    internal Action? OnMovement { get; set; }
    private bool EvidenceEnabled => ReplanDriftCells.HasValue;
    private bool _afterLanding;

    private async Task<(PositionFix?, bool)> CheckPendingAsync(int goal, CancellationToken ct)
    {
        _positionCheckRequested = false;
        try
        {
            return (await TryAnchorAsync(0, true, Suppression.None, null, true, goal, -1, ct).ConfigureAwait(false), false);
        }
        catch (LocalizationException ex) when (ex.Failure is LocalizationFailure.WeakTexture
            or LocalizationFailure.NameplateNotFound or LocalizationFailure.ZoomUnconfirmed
            or LocalizationFailure.CenteringBudgetExceeded)
        {
            _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + 15.0;
            Serilog.Log.Warning("Position recheck {Failure} at leg {Leg}, deferring 15m", ex.Failure, goal);
            return (null, true);
        }
    }

    private void QueueLanding()
    {
        _afterLanding = true;
        _anchorPolicy.QueueLayerChange();
    }

    private async Task CheckLandingFlowAsync(GroundMotionResult motion, int goal, int segment, CancellationToken ct)
    {
        if (motion.Assessment.ConsecutiveLowFlow > 0 || motion.Assessment.ConsecutiveSlide > 0)
            await RefreshLayerAsync(goal, segment, ct).ConfigureAwait(false);
        if (motion.Assessment.State == CollisionState.Free) _afterLanding = false;
    }

    private async Task RefreshLayerAsync(int goal, int segment, CancellationToken ct)
    {
        if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false) ||
            await TryAnchorAsync(0, true, Suppression.None, null, true, goal, segment, ct).ConfigureAwait(false) is null)
            throw new InvalidOperationException("LayerFixFailed");
        _afterLanding = false;
        throw new RouteDisplacedException();
    }

    internal async Task<bool> LocateForTourAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_localizer is null || !await _groundMotion.SettleAsync(ct).ConfigureAwait(false)) return false;
        _positionCheckRequested = false;
        _afterLanding = false;
        return await TryAnchorAsync(0, true, Suppression.None, null, true, -1, -1, ct).ConfigureAwait(false) is not null;
    }

    internal Task<bool> UnstuckForTourAsync(CancellationToken ct) =>
        UnstuckForTourAsync(preferEntrance: false, ct);

    internal async Task<bool> UnstuckForTourAsync(bool preferEntrance, CancellationToken ct)
    {
        if (_unstuck is null || !_groundMotion.InputsReleased || !await _groundMotion.SettleAsync(ct).ConfigureAwait(false))
            return false;
        using var recovery = _telemetry?.Measure(FishingActivity.Recovery);
        var beforeCell = CurrentCell(_twin.Current);
        bool beforeOnDock = beforeCell is { } bc && _grid.TryGet(bc, out var bcell) && bcell.Tags.HasFlag(Region.Dock);
        bool canChainEntrance = _grid.Metadata.Entrance is not null;
        var intent = (preferEntrance || beforeOnDock) && canChainEntrance
            ? RescueIntent.ChainToEntrance
            : RescueIntent.NorthOnly;

        var rescue = await _unstuck.UnstuckAsync(intent, ct).ConfigureAwait(false);
        if (!rescue.Confirmed || !rescue.HudReady || rescue.Text == RescueText.Cooling) return false;
        if (_relockPitchAsync is not null && !await _relockPitchAsync(ct).ConfigureAwait(false)) return false;
        RecordNorthReset();
        bool located = !rescue.PositionInvalidated || await LocateForTourAsync(ct).ConfigureAwait(false);
        if (!located) return false;

        if (intent == RescueIntent.NorthOnly && canChainEntrance &&
            CurrentCell(_twin.Current) is { } afterCell &&
            ((_grid.TryGet(afterCell, out var acell) && acell.Tags.HasFlag(Region.Dock)) ||
             (beforeCell is { } prev && afterCell.Layer == prev.Layer &&
              NavMath.Distance(afterCell.Col - prev.Col, afterCell.Row - prev.Row) <= 6.0)))
        {
            Serilog.Log.Warning("Post-NorthOnly rescue stayed trapped at {Cell} (before={Before}); escalating to ChainToEntrance.",
                afterCell, beforeCell);
            var entranceRescue = await _unstuck.UnstuckAsync(RescueIntent.ChainToEntrance, ct).ConfigureAwait(false);
            if (!entranceRescue.Confirmed || !entranceRescue.HudReady || entranceRescue.Text == RescueText.Cooling)
                return false;
            if (_relockPitchAsync is not null && !await _relockPitchAsync(ct).ConfigureAwait(false)) return false;
            RecordNorthReset();
            return !entranceRescue.PositionInvalidated || await LocateForTourAsync(ct).ConfigureAwait(false);
        }
        return true;
    }

    private void RecordNorthReset()
    {
        var frame = _twin.Current;
        _twin.Apply(new MotionEvent(frame.Seq + 1, frame.MonoMs, MotionEventKind.NorthReset, KeyMask.None, 0, 0, 0, true));
    }
}
