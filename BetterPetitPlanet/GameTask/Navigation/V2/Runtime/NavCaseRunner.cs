using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record NavCaseGoalDto(
    int Col,
    int Row,
    int Layer = 0,
    double ToleranceCells = 0.5,
    bool KeyTarget = true,
    double? FacingDeg = null);

public sealed record NavCaseSpecDto(
    Guid? RunId,
    string Case,
    string? Mode,
    string MapId,
    string? ProfileId,
    NavCaseGoalDto[]? Goals,
    int MaxLoops = 1,
    double TimeoutSeconds = 60,
    double? TurnDeg = null,
    int? StepCount = null);

public sealed record NavCaseCliOptions(
    string CaseFilePath,
    bool AllowLive,
    string? OutputPath,
    bool HasReviewConflict);

public sealed record NavCaseExecutionReport(
    int ExitCode,
    string? ErrorMessage,
    NavRunResult? Result,
    string? SummaryPath);

/// <summary>
/// Headless CLI runner for --nav-case=&lt;json&gt; [--nav-live] [--nav-out=&lt;json&gt;] (Section 7.1).
/// Never creates or activates a WPF main window so live runs never steal game foreground focus.
/// Exit codes: 0=Completed, 2=Args/Capability, 3=Busy, 4=Cancelled, 5=Business/EvidenceFailure, 6=ReleaseFault.
/// </summary>
public sealed class NavCaseRunner
{
    public const int ExitCompleted = 0;
    public const int ExitInvalidArgs = 2;
    public const int ExitBusy = 3;
    public const int ExitCancelled = 4;
    public const int ExitFailure = 5;
    public const int ExitReleaseFault = 6;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly INavRunCoordinator _coordinator;

    public NavCaseRunner(INavRunCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    public static bool TryParseArgs(string[] args, out NavCaseCliOptions? options)
    {
        options = null;
        if (args is null || args.Length == 0) return false;

        string? caseArg = args.FirstOrDefault(a => a.StartsWith("--nav-case=", StringComparison.OrdinalIgnoreCase));
        if (caseArg is null) return false;

        string casePath = caseArg["--nav-case=".Length..].Trim().Trim('"');
        bool allowLive = args.Any(a => a.Equals("--nav-live", StringComparison.OrdinalIgnoreCase));
        string? outArg = args.FirstOrDefault(a => a.StartsWith("--nav-out=", StringComparison.OrdinalIgnoreCase));
        string? outPath = outArg?["--nav-out=".Length..].Trim().Trim('"');
        bool reviewConflict = args.Any(a => a.StartsWith("--review-pages", StringComparison.OrdinalIgnoreCase));

        options = new NavCaseCliOptions(casePath, allowLive, outPath, reviewConflict);
        return true;
    }

    public static bool TryParseSpec(string json, bool allowLive, out NavRunRequest? request, out string? error)
    {
        request = null;
        error = null;

        NavCaseSpecDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<NavCaseSpecDto>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            error = $"InvalidCaseJson:{ex.Message}";
            return false;
        }

        if (dto is null)
        {
            error = "EmptyCaseJson";
            return false;
        }

        if (!Enum.TryParse<NavCase>(dto.Case, ignoreCase: true, out var navCase) || !Enum.IsDefined(navCase))
        {
            error = $"UnsupportedNavCase:{dto.Case}";
            return false;
        }

        var mode = RunMode.Rehearse;
        if (!string.IsNullOrWhiteSpace(dto.Mode))
        {
            if (!Enum.TryParse<RunMode>(dto.Mode, ignoreCase: true, out mode) || !Enum.IsDefined(mode))
            {
                error = $"InvalidRunMode:{dto.Mode}";
                return false;
            }
        }

        if (mode == RunMode.Live && !allowLive)
        {
            error = "LiveModeRequiresNavLiveFlag";
            return false;
        }

        if (string.IsNullOrWhiteSpace(dto.MapId))
        {
            error = "MissingMapId";
            return false;
        }

        bool fishing = mode == RunMode.Live && navCase is NavCase.FishCoast or NavCase.FishInland;
        bool continuous = fishing && dto.MaxLoops == 0 && dto.TimeoutSeconds == 0;
        if (!continuous && (dto.MaxLoops < 1 || dto.MaxLoops > 100))
        {
            error = $"MaxLoopsOutOfRange:{dto.MaxLoops}";
            return false;
        }

        double maxSeconds = fishing ? (uint.MaxValue - 1) / 1000d : 1800;
        if (!continuous && (!double.IsFinite(dto.TimeoutSeconds) || dto.TimeoutSeconds < 1 || dto.TimeoutSeconds > maxSeconds))
        {
            error = $"TimeoutOutOfRange:{dto.TimeoutSeconds}";
            return false;
        }

        if (dto.TurnDeg is double deg && (!double.IsFinite(deg) || Math.Abs(deg) > 360))
        {
            error = $"InvalidTurnDeg:{deg}";
            return false;
        }

        if (dto.StepCount is int steps && steps is < 1 or > 2)
        {
            error = $"InvalidStepCount:{steps}";
            return false;
        }

        var goalsBuilder = ImmutableArray.CreateBuilder<NavGoal>();
        if (dto.Goals is not null)
        {
            foreach (var g in dto.Goals)
            {
                if (!double.IsFinite(g.ToleranceCells) || g.ToleranceCells < 0)
                {
                    error = $"InvalidGoalTolerance:{g.ToleranceCells}";
                    return false;
                }
                if (g.FacingDeg is double f && !double.IsFinite(f))
                {
                    error = $"InvalidGoalFacing:{f}";
                    return false;
                }
                goalsBuilder.Add(new NavGoal(new CellId(g.Col, g.Row, g.Layer), g.ToleranceCells, g.KeyTarget, g.FacingDeg));
            }
        }

        Guid runId = dto.RunId is { } id && id != Guid.Empty ? id : Guid.NewGuid();
        string profileId = string.IsNullOrWhiteSpace(dto.ProfileId) ? "CN-0.2" : dto.ProfileId.Trim();

        request = new NavRunRequest(
            runId, navCase, mode, dto.MapId.Trim(), profileId,
            goalsBuilder.ToImmutable(), dto.MaxLoops,
            continuous ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(dto.TimeoutSeconds), dto.TurnDeg, dto.StepCount);
        return true;
    }

    public async Task<NavCaseExecutionReport> RunAsync(NavCaseCliOptions cli, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cli);

        if (cli.HasReviewConflict)
            return WriteAndReturn(cli.OutputPath, ExitInvalidArgs, "CannotCombineNavCaseWithReviewPages", null);

        if (string.IsNullOrWhiteSpace(cli.CaseFilePath) || !File.Exists(cli.CaseFilePath))
            return WriteAndReturn(cli.OutputPath, ExitInvalidArgs, $"CaseFileNotFound:{cli.CaseFilePath}", null);

        string json;
        try
        {
            json = await File.ReadAllTextAsync(cli.CaseFilePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return WriteAndReturn(cli.OutputPath, ExitInvalidArgs, $"CaseFileReadError:{ex.Message}", null);
        }

        if (!TryParseSpec(json, cli.AllowLive, out var request, out var parseError) || request is null)
            return WriteAndReturn(cli.OutputPath, ExitInvalidArgs, parseError ?? "InvalidCaseSpec", null);

        NavRunResult result;
        string? stopFile = Environment.GetEnvironmentVariable("BPP_NAV_STOP_FILE");
        using var stopPollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? stopWatcher = null;
        if (!string.IsNullOrWhiteSpace(stopFile))
        {
            stopWatcher = Task.Run(async () =>
            {
                while (!stopPollCts.IsCancellationRequested)
                {
                    if (File.Exists(stopFile))
                    {
                        try { File.Delete(stopFile); } catch { }
                        Serilog.Log.Information("NavCase stop file detected ({Path}); requesting clean stop.", stopFile);
                        _coordinator.RequestStop(request.RunId);
                        break;
                    }
                    try { await Task.Delay(400, stopPollCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }, CancellationToken.None);
        }
        try
        {
            result = await _coordinator.RunAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _coordinator.RequestStop(request.RunId);
            await _coordinator.Completion.ConfigureAwait(false);
            return WriteAndReturn(cli.OutputPath, ExitCancelled, "Cancelled", null);
        }
        finally
        {
            stopPollCts.Cancel();
            if (stopWatcher is not null)
                try { await stopWatcher.ConfigureAwait(false); } catch { }
        }

        int exitCode = MapExitCode(result);
        string? outPath = !string.IsNullOrWhiteSpace(cli.OutputPath)
            ? cli.OutputPath
            : !string.IsNullOrWhiteSpace(result.EvidenceDir)
                ? Path.Combine(result.EvidenceDir, "case_result.json")
                : null;

        return WriteAndReturn(outPath, exitCode, result.FailureCode, result);
    }

    public static int MapExitCode(NavRunResult result)
    {
        if (result is null) return ExitFailure;
        if (result.OwnedKeys != 0 || result.OwnedButtons != 0 || result.InFlight != 0 ||
            string.Equals(result.Outcome, "ReleaseFault", StringComparison.OrdinalIgnoreCase))
            return ExitReleaseFault;

        return result.Outcome switch
        {
            "Completed" => ExitCompleted,
            "Busy" => ExitBusy,
            "Cancelled" => ExitCancelled,
            _ when result.FailureCode is "InvalidRunId" or "InvalidParameters" or "EntranceUnsupported" or "RescueUnsupported" or "F12Unavailable" => ExitInvalidArgs,
            _ => ExitFailure
        };
    }

    private static NavCaseExecutionReport WriteAndReturn(string? outputPath, int exitCode, string? error, NavRunResult? result)
    {
        string? writtenPath = null;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var payload = new
                {
                    exitCode,
                    error,
                    timestampUtc = DateTime.UtcNow.ToString("O"),
                    result
                };
                File.WriteAllText(outputPath, JsonSerializer.Serialize(payload, JsonOptions), new UTF8Encoding(false));
                writtenPath = outputPath;
            }
            catch
            {
                // Writing summary failure must not mask the true exit code.
            }
        }
        return new NavCaseExecutionReport(exitCode, error, result, writtenPath);
    }
}
