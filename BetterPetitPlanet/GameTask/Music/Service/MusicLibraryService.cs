using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Model;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed class MusicLibraryService
{
    public const string CommonSongsFolderName = "common";
    public const string UniversalInstrumentLabel = "通用";

    private static readonly string[] SupportedExtensions = [".json", ".mid", ".midi"];
    private static readonly HashSet<string> UniversalFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        CommonSongsFolderName, "general", "universal", UniversalInstrumentLabel
    };

    private readonly ILogger<MusicLibraryService>? _logger;
    private readonly PetitScoreParser _parser;
    private readonly MidiScoreParser _midiParser;
    private readonly IConfigService _configService;

    private readonly List<PerformanceTimeline> _cachedScores = [];
    private int _currentIndex = -1;

    public IReadOnlyList<PerformanceTimeline> CachedScores => _cachedScores;
    public int CurrentIndex => _currentIndex;

    public MusicLibraryService(
        PetitScoreParser parser,
        IConfigService configService,
        ILogger<MusicLibraryService>? logger = null,
        MidiScoreParser? midiParser = null)
    {
        _parser = parser;
        _midiParser = midiParser ?? new MidiScoreParser();
        _configService = configService;
        _logger = logger;
    }

    public static bool IsSupportedScoreFile(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return SupportedExtensions.Any(supported => string.Equals(ext, supported, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<List<PerformanceTimeline>> ScanAndLoadScoresAsync(string? targetDir = null, string instrumentFilter = "全部乐器")
    {
        _cachedScores.Clear();
        _currentIndex = -1;

        var directory = FindSongsDirectory(targetDir);
        if (directory == null)
        {
            _logger?.LogInformation("Songs directory could not be located");
            return [];
        }

        try
        {
            var files = Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories)
                .Where(IsSupportedScoreFile)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);

            var midiOptions = _configService.Config.Music.MidiImport;
            foreach (var file in files)
            {
                var timeline = MidiScoreParser.IsMidiFile(file)
                    ? await _midiParser.ParseFileAsync(file, midiOptions)
                    : await _parser.ParseFileAsync(file);
                if (timeline == null) continue;

                // Files placed in the universal common/ folder (or root with no specific instrument) are tagged as 通用.
                if (IsInUniversalFolder(file, directory))
                {
                    timeline.Metadata.Instrument = UniversalInstrumentLabel;
                }

                // Instrument filter (only scores marked as universal/common are visible under every instrument filter)
                if (!string.IsNullOrWhiteSpace(instrumentFilter) && instrumentFilter != "全部乐器" &&
                    !MusicReadinessGate.IsAllInstruments(timeline.Metadata?.Instrument))
                {
                    bool matched = false;
                    if (BetterPetitPlanet.GameTask.Music.Instrument.InstrumentRegistry.Default.TryGetProfile(instrumentFilter, out var targetProfile) && targetProfile != null)
                    {
                        var aliases = targetProfile.Aliases.Append(targetProfile.Id).Append(targetProfile.DisplayName);
                        matched = aliases.Any(a =>
                            (!string.IsNullOrEmpty(timeline.Metadata?.Instrument) && timeline.Metadata.Instrument.Contains(a, StringComparison.OrdinalIgnoreCase)) ||
                            file.Contains(a, StringComparison.OrdinalIgnoreCase));
                    }
                    else
                    {
                        matched = (!string.IsNullOrEmpty(timeline.Metadata?.Instrument) && timeline.Metadata.Instrument.Contains(instrumentFilter, StringComparison.OrdinalIgnoreCase)) ||
                                  file.Contains(instrumentFilter, StringComparison.OrdinalIgnoreCase);
                    }

                    if (!matched) continue;
                }

                _cachedScores.Add(timeline);
            }

            _logger?.LogInformation("Scanned {Count} scores in {Dir}", _cachedScores.Count, directory);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to scan songs directory: {Dir}", directory);
        }

        return _cachedScores;
    }

    public PerformanceTimeline? SelectSong(int index)
    {
        if (index >= 0 && index < _cachedScores.Count)
        {
            _currentIndex = index;
            return _cachedScores[index];
        }
        return null;
    }

    public bool SyncCurrentSong(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        int idx = _cachedScores.FindIndex(s => string.Equals(s.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _currentIndex = idx;
            return true;
        }
        return false;
    }

    public PerformanceTimeline? GetNextSong()
    {
        if (_cachedScores.Count == 0) return null;
        _currentIndex = (_currentIndex + 1) % _cachedScores.Count;
        return _cachedScores[_currentIndex];
    }

    public PerformanceTimeline? GetPreviousSong()
    {
        if (_cachedScores.Count == 0) return null;
        _currentIndex = (_currentIndex - 1 + _cachedScores.Count) % _cachedScores.Count;
        return _cachedScores[_currentIndex];
    }

    public PerformanceTimeline? GetRandomSong(Random? random = null)
    {
        if (_cachedScores.Count == 0) return null;
        if (_cachedScores.Count == 1) return _cachedScores[0];

        var rnd = random ?? Random.Shared;
        int nextIndex;
        do
        {
            nextIndex = rnd.Next(_cachedScores.Count);
        } while (nextIndex == _currentIndex && _cachedScores.Count > 1);

        _currentIndex = nextIndex;
        return _cachedScores[_currentIndex];
    }

    public static bool IsInUniversalFolder(string filePath, string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(rootDirectory))
        {
            return false;
        }

        var relativePath = Path.GetRelativePath(rootDirectory, filePath);
        var relativeDir = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrWhiteSpace(relativeDir))
        {
            return false;
        }

        var segments = relativeDir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(UniversalFolderNames.Contains);
    }

    public static string? FindSongsDirectory(string? targetDir = null)
    {
        return AppPathResolver.FindDirectory(
            Path.Combine("data", "songs"),
            explicitPath: targetDir,
            predicate: dir => Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories).Any(IsSupportedScoreFile));
    }
}
