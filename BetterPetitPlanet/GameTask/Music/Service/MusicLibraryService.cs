using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Model;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed class MusicLibraryService
{
    private readonly ILogger<MusicLibraryService>? _logger;
    private readonly PetitScoreParser _parser;
    private readonly IConfigService _configService;

    private readonly object _sync = new();
    private List<PerformanceTimeline> _cachedScores = [];
    private int _currentIndex = -1;
    private int _scanVersion;

    public IReadOnlyList<PerformanceTimeline> CachedScores
    {
        get
        {
            lock (_sync)
            {
                return _cachedScores.AsReadOnly();
            }
        }
    }

    public int CurrentIndex
    {
        get
        {
            lock (_sync)
            {
                return _currentIndex;
            }
        }
    }

    public MusicLibraryService(
        PetitScoreParser parser,
        IConfigService configService,
        ILogger<MusicLibraryService>? logger = null)
    {
        _parser = parser;
        _configService = configService;
        _logger = logger;
    }

    /// <summary>
    /// 扫描目录并加载曲谱。可并发调用：内部用版本号保证只有最新一次扫描的结果生效。
    /// 返回只读快照，不会随内部缓存变化而变化。
    /// </summary>
    public async Task<IReadOnlyList<PerformanceTimeline>> ScanAndLoadScoresAsync(
        string? targetDir = null,
        string instrumentFilter = "全部乐器",
        CancellationToken cancellationToken = default)
    {
        int version = Interlocked.Increment(ref _scanVersion);

        var directory = FindSongsDirectory(targetDir);
        if (directory == null)
        {
            _logger?.LogInformation("Songs directory could not be located");

            lock (_sync)
            {
                if (version == _scanVersion)
                {
                    _cachedScores = [];
                    _currentIndex = -1;
                }
                return _cachedScores.AsReadOnly();
            }
        }

        var loaded = new List<PerformanceTimeline>();

        try
        {
            // 目录枚举放到后台，避免阻塞调用线程
            var files = await Task.Run(() =>
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive
                };
                return Directory.EnumerateFiles(directory, "*.json", options).ToArray();
            }, cancellationToken).ConfigureAwait(false);

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var timeline = await _parser.ParseFileAsync(file).ConfigureAwait(false);
                    if (timeline == null) continue;

                    if (!MatchesInstrumentFilter(timeline, file, instrumentFilter)) continue;

                    loaded.Add(timeline);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 单个文件失败不影响整体扫描
                    _logger?.LogWarning(ex, "Failed to parse score file: {File}", file);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to scan songs directory: {Dir}", directory);
        }

        lock (_sync)
        {
            // 已有更新的扫描开始，丢弃本次结果
            if (version != _scanVersion)
            {
                return _cachedScores.AsReadOnly();
            }

            _cachedScores = loaded;
            _currentIndex = -1;
            _logger?.LogInformation("Scanned {Count} scores in {Dir}", loaded.Count, directory);
            return _cachedScores.AsReadOnly();
        }
    }

    private static bool MatchesInstrumentFilter(
        PerformanceTimeline timeline,
        string filePath,
        string instrumentFilter)
    {
        if (string.IsNullOrWhiteSpace(instrumentFilter) || instrumentFilter == "全部乐器")
        {
            return true;
        }

        string fileName = Path.GetFileName(filePath);
        string? instrument = timeline.Metadata?.Instrument;

        if (BetterPetitPlanet.GameTask.Music.Instrument.InstrumentRegistry.Default
            .TryGetProfile(instrumentFilter, out var targetProfile) && targetProfile != null)
        {
            var aliases = targetProfile.Aliases
                .Append(targetProfile.Id)
                .Append(targetProfile.DisplayName);

            return aliases.Any(a =>
                (!string.IsNullOrEmpty(instrument) &&
                 instrument.Contains(a, StringComparison.OrdinalIgnoreCase)) ||
                fileName.Contains(a, StringComparison.OrdinalIgnoreCase));
        }

        return (!string.IsNullOrEmpty(instrument) &&
                instrument.Contains(instrumentFilter, StringComparison.OrdinalIgnoreCase)) ||
               fileName.Contains(instrumentFilter, StringComparison.OrdinalIgnoreCase);
    }

    public PerformanceTimeline? SelectSong(int index)
    {
        lock (_sync)
        {
            if (index >= 0 && index < _cachedScores.Count)
            {
                _currentIndex = index;
                return _cachedScores[index];
            }
            return null;
        }
    }

    public bool SyncCurrentSong(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        lock (_sync)
        {
            int idx = _cachedScores.FindIndex(s =>
                string.Equals(s.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _currentIndex = idx;
                return true;
            }
            return false;
        }
    }

    public PerformanceTimeline? GetNextSong()
    {
        lock (_sync)
        {
            if (_cachedScores.Count == 0) return null;
            _currentIndex = (_currentIndex + 1) % _cachedScores.Count;
            return _cachedScores[_currentIndex];
        }
    }

    public PerformanceTimeline? GetPreviousSong()
    {
        lock (_sync)
        {
            if (_cachedScores.Count == 0) return null;

            // _currentIndex == -1 时，上一首应为最后一首
            _currentIndex = _currentIndex <= 0
                ? _cachedScores.Count - 1
                : (_currentIndex - 1) % _cachedScores.Count;

            return _cachedScores[_currentIndex];
        }
    }

    public PerformanceTimeline? GetRandomSong(Random? random = null)
    {
        lock (_sync)
        {
            if (_cachedScores.Count == 0) return null;

            if (_cachedScores.Count == 1)
            {
                _currentIndex = 0;
                return _cachedScores[0];
            }

            var rnd = random ?? Random.Shared;
            int nextIndex;
            do
            {
                nextIndex = rnd.Next(_cachedScores.Count);
            } while (nextIndex == _currentIndex && _cachedScores.Count > 1);

            _currentIndex = nextIndex;
            return _cachedScores[_currentIndex];
        }
    }

    public static string? FindSongsDirectory(string? targetDir = null)
    {
        return AppPathResolver.FindDirectory(
            Path.Combine("data", "songs"),
            explicitPath: targetDir,
            predicate: dir =>
            {
                try
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        MatchCasing = MatchCasing.CaseInsensitive
                    };
                    return Directory.EnumerateFiles(dir, "*.json", options).Any();
                }
                catch
                {
                    return false;
                }
            });
    }
}