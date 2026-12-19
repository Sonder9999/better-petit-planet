using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.AutoInstrument.Scores;

public sealed class AutoInstrumentLibraryService(AppPathResolver paths, IConfigService config,
    PetitScoreParser petit, MIDIScoreParser MIDI, InstrumentRegistry instruments)
{
    public const string UniversalInstrument = "common";

    public static string? GetInstrumentLocalizationKey(string instrumentId) =>
        IsUniversalInstrument(instrumentId)
            ? "AutoInstrument.Instrument.Common"
            : InstrumentRegistry.GetLocalizationKey(instrumentId);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _scan = new(1);
    private IReadOnlyList<PerformanceTimeline> _scores = Array.Empty<PerformanceTimeline>();
    private int _selected = -1;

    public string LibraryDirectory => ResolveDirectory(config.Config.AutoInstrument.ScoreDirectory);
    public IReadOnlyList<PerformanceTimeline> Scores { get { lock (_gate) return _scores; } }
    public int SelectedIndex { get { lock (_gate) return _selected; } }

    private string ResolveDirectory(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return paths.DataPath("songs");
        string trimmed = configured.Trim();
        return Path.IsPathRooted(trimmed) ? Path.GetFullPath(trimmed) : paths.DataPath(trimmed);
    }

    public async Task<IReadOnlyList<PerformanceTimeline>> ScanAsync(string? instrumentId = null,
        CancellationToken cancellationToken = default)
    {
        await _scan.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = config.Config.AutoInstrument;
            var directory = ResolveDirectory(settings.ScoreDirectory);
            var results = new List<PerformanceTimeline>();
            if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (string file in Directory.EnumerateFiles(directory, "*", options).Order(StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool isMIDI = MIDIScoreParser.IsMIDIFile(file);
                    if (!isMIDI && !Path.GetExtension(file).Equals(".json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        var score = isMIDI ? await MIDI.ParseFileAsync(file, settings.MIDIImport, cancellationToken).ConfigureAwait(false) :
                            await petit.ParseFileAsync(file, cancellationToken).ConfigureAwait(false);
                        var folders = Path.GetRelativePath(directory, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (folders.SkipLast(1).Any(IsUniversalInstrument))
                            score = score.WithInstrument(UniversalInstrument);
                        else if (isMIDI && folders.Length > 1 && instruments.TryGetProfile(folders[0], out var profile))
                            score = score.WithInstrument(profile.Id);

                        if (IsCompatible(score.Metadata.Instrument, instrumentId))
                            results.Add(score);
                    }
                    catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
                    {
                        Trace.TraceWarning("AutoInstrument.ScoreSkipped ErrorType={0}", error.GetType().Name);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                string? selectedPath = _selected >= 0 ? _scores[_selected].FilePath : null;
                _scores = results.AsReadOnly();
                _selected = selectedPath is null ? -1 :
                    results.FindIndex(score => string.Equals(score.FilePath, selectedPath, StringComparison.OrdinalIgnoreCase));
                return _scores;
            }
        }
        finally
        {
            _scan.Release();
        }
    }

    public PerformanceTimeline? Select(int index)
    {
        lock (_gate)
        {
            if (index < 0 || index >= _scores.Count)
                return null;
            _selected = index;
            return _scores[index];
        }
    }

    public PerformanceTimeline? SelectAdjacent(bool next)
    {
        lock (_gate)
        {
            if (_scores.Count == 0)
                return null;
            int index = _selected < 0 ? (next ? 0 : _scores.Count - 1) :
                (_selected + (next ? 1 : -1) + _scores.Count) % _scores.Count;
            return Select(index);
        }
    }

    public PerformanceTimeline? SelectRandom(Random? random = null)
    {
        lock (_gate)
        {
            if (_scores.Count <= 1)
                return Select(0);
            random ??= Random.Shared;
            int index = random.Next(_scores.Count - (_selected < 0 ? 0 : 1));
            return Select(_selected >= 0 && index >= _selected ? index + 1 : index);
        }
    }

    public bool IsCompatible(string? scoreInstrument, string? instrumentId)
    {
        if (string.IsNullOrWhiteSpace(instrumentId) || IsUniversalInstrument(instrumentId) || IsUniversalInstrument(scoreInstrument))
            return true;
        return instruments.TryGetProfile(scoreInstrument, out var scoreProfile) &&
            instruments.TryGetProfile(instrumentId, out var target) && scoreProfile.Id == target.Id;
    }

    // Keep legacy score metadata and folder aliases independent of the display language.
    public static bool IsUniversalInstrument(string? value) => string.IsNullOrWhiteSpace(value) ||
        value.Trim().ToLowerInvariant() is UniversalInstrument or "general" or "universal" or "all" or "通用" or "全部乐器";
}
