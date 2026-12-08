using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Music.Model;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed partial class PetitScoreParser
{
    private readonly ILogger<PetitScoreParser>? _logger;

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        // 容错：忽略未知字段、枚举/日期宽松解析；按模型实际需要调整
        MissingMemberHandling = MissingMemberHandling.Ignore,
        DateParseHandling = DateParseHandling.None,
        FloatParseHandling = FloatParseHandling.Double,
        NullValueHandling = NullValueHandling.Ignore
    };

    public PetitScoreParser(ILogger<PetitScoreParser>? logger = null)
    {
        _logger = logger;
    }

    public async Task<PerformanceTimeline?> ParseFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            _logger?.LogWarning("Score file does not exist: {Path}", filePath);
            return null;
        }

        string json;
        try
        {
            // 传 token，读文件阶段可取消；ConfigureAwait(false) 保证续体不回到 UI
            json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to read score file: {Path}", filePath);
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 反序列化 + 归一化 + 段落提取是纯 CPU，放到后台，避免调用方在 UI 线程时被阻塞
        return await Task.Run(() =>
        {
            try
            {
                var score = JsonConvert.DeserializeObject<PetitSongScore>(json, JsonSettings);
                if (score == null)
                {
                    _logger?.LogWarning("Score file deserialized to null: {Path}", filePath);
                    return (PerformanceTimeline?)null;
                }

                int sequenceCount = score.Sequence?.Count ?? 0;
                if (sequenceCount == 0)
                {
                    _logger?.LogWarning("Score file is empty or invalid format: {Path}", filePath);
                    return null;
                }

                var events = ScoreNormalizer.Normalize(score);
                if (events == null || events.Count == 0)
                {
                    _logger?.LogWarning("Score file produced no valid events: {Path}", filePath);
                    return null;
                }

                // 用 long 计算，避免 checked 溢出丢整个文件；超出 int 范围时 clamp 并记录
                long totalDurationLong = events.Max(e => (long)e.TimeMs + e.DurationMs);
                int totalDuration;
                if (totalDurationLong > int.MaxValue)
                {
                    _logger?.LogWarning(
                        "Score total duration overflow, clamped. Path={Path}, Value={Value}",
                        filePath, totalDurationLong);
                    totalDuration = int.MaxValue;
                }
                else
                {
                    totalDuration = (int)totalDurationLong;
                }

                var sections = ExtractSections(events, totalDuration);

                return new PerformanceTimeline
                {
                    Metadata = score.Metadata ?? new(),
                    Events = events,
                    Sections = sections,
                    TotalDurationMs = totalDuration,
                    FilePath = filePath
                };
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to parse score file: {Path}", filePath);
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}