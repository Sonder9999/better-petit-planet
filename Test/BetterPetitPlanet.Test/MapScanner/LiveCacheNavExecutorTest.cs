using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class LiveCacheNavExecutorTest : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "live-nav-test-data", Guid.NewGuid().ToString("N"));
    private static NavigationTopology Flat()
    {
        const int rows = 5, cols = 7;
        var terrain = new int[rows, cols]; var walkable = new int[rows, cols]; var coverage = new float[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++) { terrain[r, c] = 3; walkable[r, c] = 1; coverage[r, c] = 1; }
        var model = new TerrainModel(32, rows, cols, new Dictionary<int, string>(), terrain,
            new int[rows, cols], new int[rows, cols], walkable, new Dictionary<string, object>());
        var scope = new NavigationScope("123", 2, 41, new WorldGrid(0, 0, cols, rows));
        return NavigationTopology.Build(model, new NavGrid(new float[rows, cols], new ushort[rows, cols], coverage), scope);
    }

    [Fact]
    public void MeasuredDiagonalRequiresBothFreeCardinalCorridors()
    {
        var topology = Flat();
        Assert.True(FeasibilityEvidence.HasGroundStep(topology, new(1, 1), new(2, 2)));
        Assert.False(FeasibilityEvidence.HasGroundStep(topology, new(1, 1), new(2, 2),
            new HashSet<GridCell> { new(2, 1) }));
        Assert.False(FeasibilityEvidence.HasGroundStep(topology, new(1, 1), new(2, 2),
            new HashSet<GridCell> { new(1, 2) }));
        Assert.False(FeasibilityEvidence.HasGroundStep(topology, new(1, 1), new(3, 2)));
    }

    [Fact]
    public async Task ExecutesOnlyAfterConfirmedAdjacentGridCell()
    {
        var topology = Flat();
        var io = new ScriptedIo(topology.Scope, new(1, 2));
        var store = new DynamicObstacleStore(_root, topology.Scope);
        var result = await new LiveCacheNavExecutor(topology, store, io).NavigateAsync(new(1, 2), new(5, 2));
        Assert.True(result.Success);
        Assert.Equal(4, result.Steps);
        Assert.Empty(store.ReadAll());
    }

    [Fact]
    public async Task PersistsStallRetreatsAndReplansAroundFrontCell()
    {
        var topology = Flat();
        var io = new ScriptedIo(topology.Scope, new(1, 2)) { StallFirst = true };
        var store = new DynamicObstacleStore(_root, topology.Scope);
        var result = await new LiveCacheNavExecutor(topology, store, io,
            new() { ObstacleInflationRadius = 0 }).NavigateAsync(new(1, 2), new(5, 2));
        Assert.True(result.Success, result.Detail);
        Assert.Equal(1, result.Stalls);
        Assert.Equal(1, result.Replans);
        Assert.Contains(store.ReadAll(), o => o.Cell == new GridCell(2, 2) && o.Reason == "low_motion_stall");
        Assert.DoesNotContain(new GridCell(2, 2), result.VisitedCells);
        Assert.Equal("A", io.Keys[1]);
        Assert.True(File.Exists(store.FilePath));
    }

    [Fact]
    public async Task StalledBoundaryNeverTriggersBlindReverseInput()
    {
        var topology = Flat();
        var io = new ScriptedIo(topology.Scope, new(0, 2)) { StallFirst = true };
        var result = await new LiveCacheNavExecutor(topology, new(_root, topology.Scope), io)
            .NavigateAsync(new(0, 2), new(5, 2));
        Assert.Equal(LiveCacheNavigationStatus.UnsafeRetreat, result.Status);
        Assert.Single(io.Keys);
    }

    [Fact]
    public void StallRequiresOverHalfSecondAndNoSamplingGaps()
    {
        var options = new LiveCacheNavigationOptions();
        var samples = Enumerable.Range(0, 7).Select(i => new NavigationMotionSample(TimeSpan.FromMilliseconds(i * 100), 0, 0)).ToArray();
        Assert.True(LiveCacheNavExecutor.HasSustainedStall(samples, options, TimeSpan.FromMilliseconds(800)));
        Assert.False(LiveCacheNavExecutor.HasSustainedStall(samples[..6], options, TimeSpan.FromMilliseconds(800)));
        Assert.False(LiveCacheNavExecutor.HasSustainedStall([samples[0], samples[^1]], options, TimeSpan.FromMilliseconds(800)));
        samples[3] = samples[3] with { MeanOpticalFlowPixels = 2 };
        Assert.False(LiveCacheNavExecutor.HasSustainedStall(samples, options, TimeSpan.FromMilliseconds(800)));
    }

    [Fact]
    public async Task UnknownEndpointDeniedInputScopeChangesAndCancellationDoNotPoisonStore()
    {
        var topology = Flat();
        foreach (var mode in new[] { "unknown", "denied", "scope" })
        {
            var io = new ScriptedIo(mode == "scope" ? topology.Scope with { MapId = 42 } : topology.Scope, new(1, 2))
                { Unknown = mode == "unknown", Denied = mode == "denied" };
            var store = new DynamicObstacleStore(Path.Combine(_root, mode), topology.Scope);
            var result = await new LiveCacheNavExecutor(topology, store, io).NavigateAsync(new(1, 2), new(5, 2));
            Assert.Equal(mode == "unknown" ? LiveCacheNavigationStatus.PositionUnknown : mode == "denied" ?
                LiveCacheNavigationStatus.InputDenied : LiveCacheNavigationStatus.ScopeMismatch, result.Status);
            Assert.Empty(store.ReadAll());
        }
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LiveCacheNavExecutor(topology,
            new(_root, topology.Scope), new ScriptedIo(topology.Scope, new(1, 2))).NavigateAsync(new(1, 2), new(5, 2), cancel.Token));
    }

    [Fact]
    public void ImageMotionMeasuresDifferenceAndFlow()
    {
        using var a = new Mat(64, 64, MatType.CV_8UC3, new Scalar(20, 20, 20));
        using var b = a.Clone();
        using var changed = new Mat(64, 64, MatType.CV_8UC3, new Scalar(150, 150, 150));
        Assert.True(LiveCacheNavExecutor.MeasureMotion(a, b).IsBelow(0.5, 0.5));
        Assert.True(LiveCacheNavExecutor.MeasureMotion(a, changed).MeanAbsoluteDifference > 0.5);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class ScriptedIo(NavigationScope scope, GridCell start) : ILiveCacheNavigationIo
    {
        private GridCell _cell = start;
        private bool _stalled, _retreat;
        public bool StallFirst { get; init; }
        public bool Unknown { get; init; }
        public bool Denied { get; init; }
        public List<string> Keys { get; } = new();
        public Task<NavigationPosition?> LocateAsync(CancellationToken cancellationToken) =>
            Task.FromResult<NavigationPosition?>(new(scope, _cell, "synthetic endpoint"));
        public Task<NavigationMoveResult> MoveAsync(NavigationEdge edge, string key, int holdMilliseconds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Keys.Add(key);
            if (Denied) return Task.FromResult(new NavigationMoveResult(false, scope, _cell, [], "denied"));
            if (Unknown) return Task.FromResult(new NavigationMoveResult(true, scope, null, [], "unknown"));
            if (StallFirst && !_stalled)
            {
                _stalled = true; _retreat = true;
                var motion = Enumerable.Range(0, 8).Select(i => new NavigationMotionSample(TimeSpan.FromMilliseconds(i * 100), 0, 0)).ToArray();
                return Task.FromResult(new NavigationMoveResult(true, scope, _cell, motion, "synthetic active-key stall"));
            }
            if (_retreat) _retreat = false; else _cell = edge.To;
            return Task.FromResult(new NavigationMoveResult(true, scope, _cell, [], "synthetic confirmed cell"));
        }
    }
}
