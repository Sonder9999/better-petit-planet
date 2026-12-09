using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing;

public readonly record struct FishingSightingEvaluation(
    bool IsConfirmed,
    bool ShouldPausePatrol,
    int TotalSamples,
    int HitSamples,
    double HitRate,
    long HitSpanMs,
    double SpreadX1080p,
    double SpreadY1080p,
    FishingPoint2f? ConsensusNorm);

/// <summary>
/// Sliding time-window target sighting confirmation (low-FPS robust).
/// Replaces fixed consecutive frame counts with observation span, hit count, hit rate, and 1080p spatial spread checks.
/// </summary>
public sealed class FishingSightingWindow
{
    private readonly record struct Sample(long TimestampMs, bool IsHit, FishingPoint2f? NormCenter);

    private readonly List<Sample> _samples = new(64);
    private int _windowMs;
    private int _minSpanMs;
    private int _minHitSamples;
    private double _minHitRate;
    private double _maxSpread1080p;
    private int _patrolPauseWindowMs;

    public FishingSightingWindow(
        int windowMs = 1000,
        int minSpanMs = 400,
        int minHitSamples = 2,
        double minHitRate = 0.50,
        double maxSpread1080p = 150.0,
        int patrolPauseWindowMs = 500)
    {
        Configure(windowMs, minSpanMs, minHitSamples, minHitRate, maxSpread1080p, patrolPauseWindowMs);
    }

    public void Configure(
        int windowMs,
        int minSpanMs,
        int minHitSamples,
        double minHitRate,
        double maxSpread1080p,
        int patrolPauseWindowMs)
    {
        _windowMs = Math.Max(100, windowMs);
        _minSpanMs = Math.Max(0, minSpanMs);
        _minHitSamples = Math.Max(1, minHitSamples);
        _minHitRate = Math.Clamp(minHitRate, 0.05, 1.0);
        _maxSpread1080p = Math.Max(10.0, maxSpread1080p);
        _patrolPauseWindowMs = Math.Clamp(patrolPauseWindowMs, 100, _windowMs);
    }

    public void ConfigureFrom(FishingControlOptions options)
    {
        Configure(
            options.SightingWindowMs,
            options.SightingMinSpanMs,
            options.SightingMinHitSamples,
            options.SightingMinHitRate,
            options.SightingMaxSpread1080p,
            options.PatrolPauseWindowMs);
    }

    public void Record(long timestampMs, FishingPoint2f? targetNorm)
    {
        Prune(timestampMs);
        _samples.Add(new Sample(timestampMs, targetNorm.HasValue, targetNorm));
    }

    public void Reset() => _samples.Clear();

    public bool IsConfirmed(long nowMs) => Evaluate(nowMs).IsConfirmed;

    public bool ShouldPausePatrol(long nowMs) => Evaluate(nowMs).ShouldPausePatrol;

    public FishingSightingEvaluation Evaluate(long nowMs)
    {
        Prune(nowMs);
        if (_samples.Count == 0)
            return default;

        int total = _samples.Count;
        int hits = 0;
        long firstHitMs = long.MaxValue;
        long lastHitMs = long.MinValue;
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        double sumX = 0.0, sumY = 0.0;

        int pauseTotal = 0;
        int pauseHits = 0;
        double pMinX = double.MaxValue, pMaxX = double.MinValue;
        double pMinY = double.MaxValue, pMaxY = double.MinValue;
        long pauseCutoff = nowMs - _patrolPauseWindowMs;

        for (int i = 0; i < _samples.Count; i++)
        {
            var s = _samples[i];
            bool inPauseWin = s.TimestampMs >= pauseCutoff;
            if (inPauseWin)
                pauseTotal++;

            if (!s.IsHit || s.NormCenter is not { } pt)
                continue;

            hits++;
            if (s.TimestampMs < firstHitMs) firstHitMs = s.TimestampMs;
            if (s.TimestampMs > lastHitMs) lastHitMs = s.TimestampMs;

            double x1080 = pt.X * 1920.0;
            double y1080 = pt.Y * 1080.0;
            if (x1080 < minX) minX = x1080;
            if (x1080 > maxX) maxX = x1080;
            if (y1080 < minY) minY = y1080;
            if (y1080 > maxY) maxY = y1080;
            sumX += pt.X;
            sumY += pt.Y;

            if (inPauseWin)
            {
                pauseHits++;
                if (x1080 < pMinX) pMinX = x1080;
                if (x1080 > pMaxX) pMaxX = x1080;
                if (y1080 < pMinY) pMinY = y1080;
                if (y1080 > pMaxY) pMaxY = y1080;
            }
        }

        double hitRate = (double)hits / total;
        long hitSpanMs = hits >= 2 ? (lastHitMs - firstHitMs) : 0;
        double spreadX = hits >= 2 ? (maxX - minX) : 0.0;
        double spreadY = hits >= 2 ? (maxY - minY) : 0.0;

        bool confirmed =
            hits >= _minHitSamples &&
            hitSpanMs >= _minSpanMs &&
            hitRate >= _minHitRate &&
            spreadX <= _maxSpread1080p &&
            spreadY <= _maxSpread1080p;

        double pauseHitRate = pauseTotal > 0 ? (double)pauseHits / pauseTotal : 0.0;
        double pauseSpreadX = pauseHits >= 2 ? (pMaxX - pMinX) : 0.0;
        double pauseSpreadY = pauseHits >= 2 ? (pMaxY - pMinY) : 0.0;

        bool shouldPause =
            pauseHits >= _minHitSamples &&
            pauseHitRate >= _minHitRate &&
            pauseSpreadX <= _maxSpread1080p &&
            pauseSpreadY <= _maxSpread1080p;

        FishingPoint2f? consensus = hits > 0
            ? new FishingPoint2f((float)(sumX / hits), (float)(sumY / hits))
            : null;

        return new FishingSightingEvaluation(
            confirmed,
            shouldPause,
            total,
            hits,
            hitRate,
            hitSpanMs,
            spreadX,
            spreadY,
            consensus);
    }

    private void Prune(long nowMs)
    {
        long cutoff = nowMs - _windowMs;
        int removeCount = 0;
        while (removeCount < _samples.Count && _samples[removeCount].TimestampMs < cutoff)
            removeCount++;
        if (removeCount > 0)
            _samples.RemoveRange(0, removeCount);
    }
}
