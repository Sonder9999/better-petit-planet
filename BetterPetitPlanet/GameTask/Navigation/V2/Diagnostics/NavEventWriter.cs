using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;

public sealed record NavRunManifest(
    string RunId,
    string Case,
    string Mode,
    string MapId,
    string MapRevision,
    string ProfileId,
    int ViewportWidth,
    int ViewportHeight,
    int ViewportDpi,
    string StartedUtc,
    string SchemaVersion = "nav-v2-1.0");

public sealed record NavRunSummary(
    string RunId,
    string Outcome,
    string? FailureCode,
    string EvidenceDir,
    double TotalDistanceM,
    int MapOpens,
    int OwnedKeys,
    int OwnedButtons,
    int InFlight,
    int CompletedGoals,
    double? ArrivalErrorCells,
    double? MaxErrorCells,
    double? P95ErrorCells,
    int FixCount,
    int TurnCount,
    int JumpCount,
    int RecoveryCount,
    bool DiagnosticsIncomplete,
    ImmutableArray<int> TurnNetDxReceipts,
    ImmutableArray<double> JumpPromptScores);

/// <summary>
/// Structured diagnostic writer for Navigation V2 runs (Section 4.5).
/// Writes manifest.json, plan.json, events.jsonl, and summary.json under data/navigation/diagnostics/&lt;runId&gt;/.
/// I/O failures never throw or delay input draining; instead DiagnosticsIncomplete is marked true.
/// </summary>
public sealed class NavEventWriter : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions PrettyOptions = new(JsonOptions)
    {
        WriteIndented = true
    };

    private const int MaxRetainedRuns = 15;
    private readonly object _sync = new();
    private readonly bool _diskEnabled;
    private readonly string _runId;
    private readonly List<double> _errorSamples = [];
    private readonly List<int> _turnNetDx = [];
    private readonly List<double> _jumpScores = [];
    private StreamWriter? _eventStream;
    private double _totalDistanceM;
    private int _fixCount;
    private int _turnCount;
    private int _jumpCount;
    private int _recoveryCount;
    private int _disposed;

    public string EvidenceDir { get; }
    public bool DiagnosticsIncomplete { get; private set; }
    public string? LastWriteError { get; private set; }

    public NavEventWriter(string runId, string? diagnosticsRoot = null)
    {
        _runId = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N") : runId;
        string defaultRoot = Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "diagnostics");
        string root = string.IsNullOrWhiteSpace(diagnosticsRoot) ? defaultRoot : diagnosticsRoot;
        bool isDefaultRoot = string.IsNullOrWhiteSpace(diagnosticsRoot) ||
                             BetterPetitPlanet.Core.Services.DiagnosticPolicy.PathsEqual(diagnosticsRoot, defaultRoot);
        _diskEnabled = !isDefaultRoot || BetterPetitPlanet.Core.Services.DiagnosticPolicy.IsDiagnosticArtifactsEnabled;
        EvidenceDir = _diskEnabled ? Path.Combine(root, _runId) : string.Empty;

        if (!_diskEnabled)
            return;

        try
        {
            Directory.CreateDirectory(EvidenceDir);
            BetterPetitPlanet.Core.Services.DiagnosticPolicy.PruneOldEntries(
                root, MaxRetainedRuns, directories: true, protectedPath: EvidenceDir);
            _eventStream = new StreamWriter(
                new FileStream(Path.Combine(EvidenceDir, "events.jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };
        }
        catch (Exception ex)
        {
            MarkIncomplete(ex);
        }
    }

    public void WriteManifest(NavRunManifest manifest)
    {
        WriteJsonFile("manifest.json", manifest);
    }

    public void WritePlan(RoutePlan plan)
    {
        var payload = new
        {
            map = $"{plan.Map.Id}@{plan.Map.Revision}",
            plan.OverlayVersion,
            plan.StartSeq,
            plan.ProfileId,
            plan.TotalSeconds,
            plan.CostSeconds,
            plan.Calibrated,
            plan.GoalEndIndices,
            anchors = plan.Anchors,
            segments = plan.Segments.Select((s, idx) => new
            {
                index = idx,
                kind = s.Kind.ToString(),
                keys = s.Keys.ToString(),
                s.TurnDeg,
                s.TurnPairId,
                s.PreTurnMs,
                s.HoldMs,
                s.ExpectedSeconds,
                s.DriftAfterCells,
                s.CanAnchorAfter,
                edgeCount = s.Edges.Length,
                lengthM = s.Edges.Sum(e => e.LengthM),
                endCol = s.ExpectedEnd.Col,
                endRow = s.ExpectedEnd.Row,
                endLayer = s.ExpectedEnd.Layer
            })
        };
        WriteJsonFile("plan.json", payload);
    }

    public void WriteStateChange(long seq, long monoMs, string fromState, string toState, string? detail = null)
    {
        WriteEventLine(new
        {
            run = _runId,
            seq,
            monoMs,
            @event = "StateChanged",
            from = fromState,
            to = toState,
            detail
        });
    }

    public void WriteFixApplied(
        MapKey map,
        TwinFrame predictedBefore,
        PositionFix observed,
        FixReason reason,
        double metersPerCell,
        int mapOpens,
        int ownedKeys,
        int leg = 0,
        int segment = 0)
    {
        double dx = double.IsFinite(predictedBefore.State.Col) ? observed.Point.Col - predictedBefore.State.Col : double.NaN;
        double dy = double.IsFinite(predictedBefore.State.Row) ? observed.Point.Row - predictedBefore.State.Row : double.NaN;
        double errCells = double.IsFinite(dx) && double.IsFinite(dy) ? NavMath.Distance(dx, dy) : observed.ErrorCells;
        double errM = errCells * metersPerCell;
        bool layerMatch = !observed.Layer.HasValue || observed.Layer.Value == predictedBefore.State.Layer;

        lock (_sync)
        {
            _fixCount++;
            if (double.IsFinite(errCells)) _errorSamples.Add(errCells);
        }

        WriteEventLine(new
        {
            run = _runId,
            seq = predictedBefore.Seq,
            monoMs = observed.CapturedMs,
            @event = "FixApplied",
            map = $"{map.Id}@{map.Revision}",
            overlay = predictedBefore.OverlayVersion,
            leg,
            segment,
            reason = reason.ToString(),
            pred = double.IsFinite(predictedBefore.State.Col)
                ? new[] { predictedBefore.State.Col, predictedBefore.State.Row, predictedBefore.State.Layer }
                : null,
            obs = new[] { observed.Point.Col, observed.Point.Row, observed.Layer ?? predictedBefore.State.Layer },
            deltaCells = double.IsFinite(dx) && double.IsFinite(dy) ? new[] { dx, dy } : null,
            errorCells = errCells,
            errorM = errM,
            layerMatch,
            cameraDeg = predictedBefore.State.CameraYawDeg,
            bodyDeg = observed.BodyYawDeg ?? predictedBefore.State.BodyYawDeg,
            offsetDeg = predictedBefore.State.CameraOffsetFromNorthDeg,
            speedMps = predictedBefore.State.SpeedMps,
            driftCells = predictedBefore.State.EstimatedDriftCells,
            mapOpens,
            score = observed.Score,
            frameId = observed.EvidenceId,
            ownedKeys
        });
    }

    public void WriteTurn(long seq, long monoMs, CameraReceipt receipt, double intervalMs, string scope)
    {
        lock (_sync)
        {
            _turnCount++;
            _turnNetDx.Add(receipt.NetDx);
        }

        WriteEventLine(new
        {
            run = _runId,
            seq,
            monoMs,
            @event = "Turn",
            receiptId = receipt.Id,
            requestedDeg = receipt.RequestedDeg,
            beforeDeg = receipt.BeforeDeg,
            sentDx = receipt.SentDx,
            netDx = receipt.NetDx,
            intervalMs,
            scope,
            completed = receipt.Completed,
            profile = receipt.ProfileId
        });
    }

    public void WriteJump(
        long seq,
        long monoMs,
        int stepIndex,
        double promptScore,
        long downMs,
        long upMs,
        bool disappeared,
        bool relit,
        int targetLayer,
        int mapOpens)
    {
        lock (_sync)
        {
            _jumpCount++;
            if (double.IsFinite(promptScore)) _jumpScores.Add(promptScore);
        }

        WriteEventLine(new
        {
            run = _runId,
            seq,
            monoMs,
            @event = "Jump",
            stepIndex,
            promptScore,
            downMs,
            upMs,
            disappeared,
            relit,
            targetLayer,
            mapOpens
        });
    }

    public void WriteRecovery(
        long seq,
        long monoMs,
        CollisionAssessment assessment,
        RecoveryDecision decision,
        string planRevision)
    {
        lock (_sync) { _recoveryCount++; }

        WriteEventLine(new
        {
            run = _runId,
            seq,
            monoMs,
            @event = "Recovery",
            flow = assessment.State.ToString(),
            validBlocks = assessment.ValidBlocks,
            forwardRatio = assessment.ForwardRatio,
            meanLateral = assessment.MeanLateralNormPerSec,
            contact = decision.ContactCell?.ToString(),
            retreat = decision.RetreatCell?.ToString(),
            action = decision.Action.ToString(),
            overlayVersion = decision.OverlayVersion,
            planRevision,
            reason = decision.Reason
        });
    }

    public void WriteSegmentDone(long seq, long monoMs, int segmentIndex, SegmentKind kind, double distanceM, TwinFrame pose, int mapOpens)
    {
        lock (_sync) { _totalDistanceM += Math.Max(0, distanceM); }

        WriteEventLine(new
        {
            run = _runId,
            seq,
            monoMs,
            @event = "SegmentDone",
            segment = segmentIndex,
            kind = kind.ToString(),
            distanceM,
            col = pose.State.Col,
            row = pose.State.Row,
            layer = pose.State.Layer,
            driftCells = pose.State.EstimatedDriftCells,
            cameraDeg = pose.State.CameraYawDeg,
            bodyDeg = pose.State.BodyYawDeg,
            mapOpens
        });
    }

    public void WriteStopped(long seq, long stopAtMs, long releaseAtMs, int ownedKeys, int ownedButtons, int inFlight, string reason)
    {
        WriteEventLine(new
        {
            run = _runId,
            seq,
            monoMs = releaseAtMs,
            @event = "Stopped",
            stopAt = stopAtMs,
            releaseAt = releaseAtMs,
            drainMs = Math.Max(0, releaseAtMs - stopAtMs),
            ownedKeys,
            ownedButtons,
            inFlight,
            reason
        });
    }

    public NavRunSummary WriteSummary(NavRunResult result)
    {
        NavRunSummary summary;
        lock (_sync)
        {
            double? maxErr = _errorSamples.Count > 0 ? _errorSamples.Max() : result.ArrivalErrorCells;
            double? p95Err = _errorSamples.Count > 0 ? Percentile(_errorSamples, 0.95) : result.ArrivalErrorCells;
            summary = new NavRunSummary(
                RunId: _runId,
                Outcome: result.Outcome,
                FailureCode: result.FailureCode,
                EvidenceDir: EvidenceDir,
                TotalDistanceM: _totalDistanceM,
                MapOpens: result.MapOpens,
                OwnedKeys: result.OwnedKeys,
                OwnedButtons: result.OwnedButtons,
                InFlight: result.InFlight,
                CompletedGoals: result.CompletedGoals,
                ArrivalErrorCells: result.ArrivalErrorCells,
                MaxErrorCells: maxErr,
                P95ErrorCells: p95Err,
                FixCount: _fixCount,
                TurnCount: _turnCount,
                JumpCount: _jumpCount,
                RecoveryCount: _recoveryCount,
                DiagnosticsIncomplete: DiagnosticsIncomplete,
                TurnNetDxReceipts: _turnNetDx.ToImmutableArray(),
                JumpPromptScores: _jumpScores.ToImmutableArray());
        }

        WriteJsonFile("summary.json", summary);
        return summary;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_sync)
        {
            try
            {
                _eventStream?.Flush();
                _eventStream?.Dispose();
            }
            catch (Exception ex)
            {
                MarkIncomplete(ex);
            }
            finally
            {
                _eventStream = null;
            }
        }
    }

    private void WriteEventLine(object payload)
    {
        if (!_diskEnabled) return;
        lock (_sync)
        {
            if (_eventStream is null)
            {
                DiagnosticsIncomplete = true;
                return;
            }
            try
            {
                _eventStream.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
            }
            catch (Exception ex)
            {
                MarkIncomplete(ex);
            }
        }
    }

    private void WriteJsonFile(string fileName, object payload)
    {
        if (!_diskEnabled) return;
        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(EvidenceDir);
                string path = Path.Combine(EvidenceDir, fileName);
                File.WriteAllText(path, JsonSerializer.Serialize(payload, PrettyOptions), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                MarkIncomplete(ex);
            }
        }
    }

    private void MarkIncomplete(Exception ex)
    {
        DiagnosticsIncomplete = true;
        LastWriteError = ex.Message;
    }

    private static double Percentile(List<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return 0;
        int idx = (int)Math.Clamp(Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }
}
