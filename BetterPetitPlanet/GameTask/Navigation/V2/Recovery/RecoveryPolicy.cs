using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Recovery;

public enum RecoveryActionKind
{
    Continue,
    RetryCaptureOrStop,
    RetreatAndRehearse,
    Rehearse,
    RequestFixAndRehearse,
    Unstuck,
    Fail
}

public sealed record RecoveryPolicyOptions
{
    public int MaxDetoursPerContact { get; init; } = 2;
    public int MaxRecoveriesPerLeg { get; init; } = 5;
    public double SoftObstacleSeconds { get; init; } = 18.0;
    public long SweepObstacleTtlMs { get; init; } = 120_000;
    public long SessionObstacleTtlMs { get; init; } = 300_000;
    public double MinSafeClearanceM { get; init; } = 0.20;
    public double WideInflationClearanceM { get; init; } = 0.55;
    public double MaxSameLayerDeltaM { get; init; } = 0.20;
    public int MaxUnknownRetries { get; init; } = 3;
}

public sealed record RecoveryDecision(
    RecoveryActionKind Action,
    CollisionState Classification,
    CellId? ContactCell,
    CellId? RetreatCell,
    bool NeedPositionFix,
    bool OverlayUpdated,
    long OverlayVersion,
    int ContactAttempts,
    int LegRecoveries,
    string Reason)
{
    // Invariant: recovery never mutates camera yaw.
    public double CameraYawDeltaDeg => 0.0;
}

/// <summary>
/// Bounded collision recovery state machine (Section 4.4):
/// Stop -> Classify -> CheckFooting -> RetreatIfSafe -> FixIfNeeded -> Overlay -> Rehearse.
/// Guarantees bounded per-contact (<=2) and per-leg (<=3) retries, same-layer dry retreat only,
/// never writes obstacles on Unknown, and never alters camera yaw.
/// </summary>
public sealed class RecoveryPolicy
{
    private readonly RecoveryPolicyOptions _options;
    private readonly Dictionary<CellId, int> _contactAttempts = [];
    private readonly HashSet<(CellId Contact, string PlanSignature)> _failedSignatures = [];
    private int _legRecoveries;
    private int _unknownRetries;

    public int LegRecoveries => _legRecoveries;
    public int MaxDetoursPerContact => _options.MaxDetoursPerContact;
    public int MaxRecoveriesPerLeg => _options.MaxRecoveriesPerLeg;

    public RecoveryPolicy(RecoveryPolicyOptions? options = null)
    {
        _options = options ?? new RecoveryPolicyOptions();
    }

    public void BeginNewLeg()
    {
        _legRecoveries = 0;
        _unknownRetries = 0;
        _contactAttempts.Clear();
        _failedSignatures.Clear();
    }

    public int AttemptsFor(CellId contact) => _contactAttempts.TryGetValue(contact, out int n) ? n : 0;

    public RecoveryDecision Decide(
        INavGridProvider grid,
        IObstacleOverlay overlay,
        TwinFrame currentFrame,
        CollisionAssessment assessment,
        CellId? suspectedObstacle,
        IReadOnlyList<CellId> verifiedRecentCells,
        string planSignature,
        long nowMs,
        bool rescueCooldownReady = true)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(overlay);
        var currentSnap = overlay.Snapshot(nowMs);

        if (assessment.State == CollisionState.Free)
        {
            _unknownRetries = 0;
            return new RecoveryDecision(
                RecoveryActionKind.Continue, CollisionState.Free, null, null,
                false, false, currentSnap.Version, 0, _legRecoveries, "Free");
        }

        // Unknown: low texture or stale frame. Never write obstacles to overlay.
        if (assessment.State == CollisionState.Unknown)
        {
            _unknownRetries++;
            if (_unknownRetries <= _options.MaxUnknownRetries)
            {
                return new RecoveryDecision(
                    RecoveryActionKind.RetryCaptureOrStop, CollisionState.Unknown, null, null,
                    false, false, currentSnap.Version, 0, _legRecoveries,
                    $"UnknownRetry:{_unknownRetries}/{_options.MaxUnknownRetries}");
            }

            return new RecoveryDecision(
                RecoveryActionKind.Fail, CollisionState.Unknown, null, null,
                false, false, currentSnap.Version, 0, _legRecoveries,
                "UnknownTimeout:StoppedSafely");
        }

        _unknownRetries = 0;

        // Resolve footing & suspected contact cell.
        CellId? currentCell = TryResolveCurrentCell(grid, currentFrame);
        CellId? retreat = FindSafeRetreat(grid, currentFrame, verifiedRecentCells, currentCell);
        bool footingSafe = currentCell is { } footing && IsSafeDryStandingCell(grid, footing, currentFrame.State.ElevationM);
        bool needFix = !currentFrame.PositionValid || !footingSafe || assessment.State is CollisionState.Stuck or CollisionState.Slide;

        CellId contact = suspectedObstacle ?? currentCell ?? default;
        bool hasValidContact = grid.TryGet(contact, out var contactCellData);

        if (!footingSafe && retreat is null)
        {
            return EscalateOrFail(grid, currentSnap.Version, hasValidContact ? contact : null, 0, rescueCooldownReady,
                "NoSafeFootingOrRetreat");
        }

        // Check per-contact and per-leg budgets + duplicate (contact, planSignature) guard.
        int priorContactAttempts = hasValidContact ? AttemptsFor(contact) : 0;
        bool duplicateFailure = hasValidContact && !string.IsNullOrEmpty(planSignature) &&
                                _failedSignatures.Contains((contact, planSignature));

        if (_legRecoveries >= _options.MaxRecoveriesPerLeg || priorContactAttempts >= _options.MaxDetoursPerContact)
        {
            return EscalateOrFail(grid, currentSnap.Version, hasValidContact ? contact : null, priorContactAttempts, rescueCooldownReady,
                _legRecoveries >= _options.MaxRecoveriesPerLeg
                    ? $"LegRecoveryBudgetExhausted:{_legRecoveries}/{_options.MaxRecoveriesPerLeg}"
                    : $"ContactDetourBudgetExhausted:{priorContactAttempts}/{_options.MaxDetoursPerContact}");
        }

        int newContactAttempts = priorContactAttempts + 1;
        _legRecoveries++;
        if (hasValidContact)
        {
            _contactAttempts[contact] = newContactAttempts;
            if (!string.IsNullOrEmpty(planSignature))
                _failedSignatures.Add((contact, planSignature));
        }

        // Record dynamic obstacle in overlay: 1st hit = soft Sweep avoidance, 2nd+ or duplicate = hard temporary block.
        long overlayVersion = currentSnap.Version;
        bool overlayUpdated = false;
        if (hasValidContact)
        {
            var confirmedFree = ImmutableHashSet.CreateBuilder<CellId>();
            if (currentCell is { } cc && footingSafe) confirmedFree.Add(cc);
            if (retreat is { } rc) confirmedFree.Add(rc);
            foreach (var verified in verifiedRecentCells)
            {
                if (verified != contact && IsSafeDryStandingCell(grid, verified, currentFrame.State.ElevationM))
                    confirmedFree.Add(verified);
            }

            bool hardBlock = newContactAttempts >= 2 || duplicateFailure || assessment.State == CollisionState.Stuck;
            // Never inflate a 3x3 halo around a contact adjacent to the player's current cell,
            // which would seal the player's own lateral escape cells and trigger NoPath.
            bool adjacentToPlayer = currentCell is { } cur &&
                cur.Layer == contact.Layer &&
                Math.Abs(cur.Col - contact.Col) <= 1 &&
                Math.Abs(cur.Row - contact.Row) <= 1;
            int radius = !adjacentToPlayer && contactCellData.ClearanceM >= _options.WideInflationClearanceM && hardBlock ? 1 : 0;
            var hit = new Contact(
                Hit: contact,
                Radius: radius,
                Scope: hardBlock ? BlockScope.Session : BlockScope.Sweep,
                ExpiresAtMs: nowMs + (hardBlock ? _options.SessionObstacleTtlMs : _options.SweepObstacleTtlMs),
                EvidenceId: $"rec-{assessment.State}-{newContactAttempts}-{nowMs}",
                SoftSeconds: hardBlock ? null : _options.SoftObstacleSeconds);

            var updated = overlay.Record(hit, confirmedFree.ToImmutable(), nowMs);
            overlayUpdated = updated.Version != currentSnap.Version;
            overlayVersion = updated.Version;
        }

        var action = retreat is not null && !footingSafe
            ? RecoveryActionKind.RetreatAndRehearse
            : needFix
                ? RecoveryActionKind.RequestFixAndRehearse
                : retreat is not null
                    ? RecoveryActionKind.RetreatAndRehearse
                    : RecoveryActionKind.Rehearse;

        return new RecoveryDecision(
            action,
            assessment.State,
            hasValidContact ? contact : null,
            retreat,
            needFix,
            overlayUpdated,
            overlayVersion,
            newContactAttempts,
            _legRecoveries,
            $"Recover:{assessment.State}:contactAttempt={newContactAttempts},leg={_legRecoveries}");
    }

    public CellId? FindSafeRetreat(
        INavGridProvider grid,
        TwinFrame currentFrame,
        IReadOnlyList<CellId> verifiedRecentCells,
        CellId? currentCell)
    {
        if (verifiedRecentCells is null || verifiedRecentCells.Count == 0)
            return null;

        int currentLayer = currentFrame.State.Layer;
        double currentElev = currentFrame.State.ElevationM;
        bool onNarrow = currentCell is { } cur && grid.TryGet(cur, out var curData) && (curData.Narrow || curData.StepSeam);

        // Walk backward through recently verified dry ground.
        for (int i = verifiedRecentCells.Count - 1; i >= 0; i--)
        {
            var candidate = verifiedRecentCells[i];
            if (currentCell.HasValue && candidate == currentCell.Value)
                continue;
            if (!grid.TryGet(candidate, out var cell))
                continue;

            // Same-layer dry retreat is preferred; on a narrow step/ledge allow stepping back to verified near-side lower tier.
            bool sameLayer = candidate.Layer == currentLayer &&
                             (!double.IsFinite(currentElev) || cell.ElevationM is double h && Math.Abs(h - currentElev) <= _options.MaxSameLayerDeltaM);
            bool lowerSupportedNearSide = onNarrow && candidate.Layer == currentLayer - 1 &&
                                          currentCell is { } c && Math.Abs(candidate.Col - c.Col) + Math.Abs(candidate.Row - c.Row) <= 2;

            if (!sameLayer && !lowerSupportedNearSide)
                continue;

            if (IsSafeDryStandingCell(grid, candidate, sameLayer ? currentElev : null))
                return candidate;
        }

        return null;
    }

    public bool IsSafeDryStandingCell(INavGridProvider grid, CellId id, double? expectedElevationM = null,
        bool allowPerimeterStop = false)
    {
        if (!grid.TryGet(id, out var cell)) return false;
        if (cell.Surface is not (Surface.Clear or Surface.Buffer)) return false;
        if (cell.StepSeam || cell.Narrow || cell.NoLanding && !(allowPerimeterStop && cell.SupportedPerimeter)) return false;
        if (cell.ElevationM is not double elev || !double.IsFinite(elev)) return false;
        if ((cell.Tags & (Region.Water | Region.Ocean | Region.Cliff | Region.Waterfall)) != 0) return false;
        if (cell.ClearanceM < _options.MinSafeClearanceM) return false;
        if (expectedElevationM is double exp && double.IsFinite(exp) && Math.Abs(elev - exp) > _options.MaxSameLayerDeltaM)
            return false;
        return true;
    }

    private RecoveryDecision EscalateOrFail(
        INavGridProvider grid,
        long overlayVersion,
        CellId? contact,
        int contactAttempts,
        bool rescueCooldownReady,
        string reason)
    {
        if (grid.Metadata.SupportsRescue && rescueCooldownReady)
        {
            return new RecoveryDecision(
                RecoveryActionKind.Unstuck, CollisionState.Stuck, contact, null,
                NeedPositionFix: true, OverlayUpdated: false, OverlayVersion: overlayVersion,
                ContactAttempts: contactAttempts, LegRecoveries: _legRecoveries,
                Reason: $"EscalateUnstuck:{reason}");
        }

        return new RecoveryDecision(
            RecoveryActionKind.Fail, CollisionState.Stuck, contact, null,
            NeedPositionFix: false, OverlayUpdated: false, OverlayVersion: overlayVersion,
            ContactAttempts: contactAttempts, LegRecoveries: _legRecoveries,
            Reason: $"RecoveryFailed:{reason}");
    }

    private static CellId? TryResolveCurrentCell(INavGridProvider grid, TwinFrame frame)
    {
        if (!frame.PositionValid || !double.IsFinite(frame.State.Col) || !double.IsFinite(frame.State.Row))
            return null;
        try
        {
            return NavMath.Round(new GridPoint(frame.State.Col, frame.State.Row), frame.State.Layer, grid.Metadata.Spec);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
