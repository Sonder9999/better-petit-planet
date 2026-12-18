using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Navigation.V2;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed partial class Phase1LiveReadinessTest
{
    private sealed class StubConfigService : IConfigService
    {
        public AppConfig Config { get; } = new();
        public void Save() { }
        public Task SaveAsync() => Task.CompletedTask;
        public void Reload() { }
    }

    private sealed class ScriptedUnstuck(string script, List<string> events) : IUnstuckService
    {
        private readonly Queue<string> _steps = new(script.Split(','));
        public Task<RescueResult> UnstuckAsync(RescueIntent intent, CancellationToken ct)
        {
            events.Add(intent.ToString());
            var step = _steps.Dequeue();
            var text = Enum.Parse<RescueText>(step.TrimEnd('?'));
            bool confirmed = !step.EndsWith('?') && text != RescueText.Cooling;
            return Task.FromResult(new RescueResult(text, confirmed, true, confirmed, null, null, "test"));
        }
    }

    private sealed class GeneratedFrames(Func<int, Mat> image) : ICaptureFrameSource
    {
        private int _index;
        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            int i = _index++;
            var mat = image(i).Clone();
            var vp = new NormalizedViewport(0, 0, mat.Width, mat.Height, 96, 1);
            return ValueTask.FromResult<CapturedFrame?>(new CapturedFrame(mat, vp, i * 100, i * 100 + 10, $"test-{i}"));
        }
    }

    private sealed class FixedGridSource(INavGridProvider grid) : INavMapSource
    {
        public ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct = default) => ValueTask.FromResult(grid);
    }

    private sealed class CountingNavInput(Action onMoveRelative) : INavInput
    {
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport { get; } = new(0, 0, 2560, 1440, 144, 1);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) => ValueTask.FromResult<IAsyncDisposable>(new Noop());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) => Task.CompletedTask;
        public Task ClickAsync(Uv target, CancellationToken ct) => Task.CompletedTask;
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => Task.CompletedTask;
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) { onMoveRelative(); return Task.FromResult(1); }
        public Task ReleaseAsync() => Task.CompletedTask;
        private sealed class Noop : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class FixedLocalizer(PositionFix fix) : IPositionFixProvider
    {
        public Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct) => Task.FromResult(fix);
    }

    private sealed class FixedUnstuck(RescueResult res) : IUnstuckService
    {
        public Task<RescueResult> UnstuckAsync(RescueIntent intent, CancellationToken ct) => Task.FromResult(res);
    }

    private sealed class StubLiveFactory(INavInput input, IPositionFixProvider loc, IUnstuckService unstuck,
        ICaptureFrameSource? frames = null) : INavLiveRuntimeFactory
    {
        public ValueTask<NavLiveRuntimeContext> CreateAsync(NavRunRequest request, INavGridProvider grid, CancellationToken ct) =>
            ValueTask.FromResult(new NavLiveRuntimeContext(input, frames ?? new NullFrameSource(), loc, unstuck, null, () => (0, 0, 0, false)));
    }

    private sealed class NullFrameSource : ICaptureFrameSource
    {
        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct) => ValueTask.FromResult<CapturedFrame?>(null);
    }

    private sealed class StubMapInput(List<Uv> clicks) : INavInput
    {
        public int MapTaps { get; private set; }
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport { get; } = new(0, 0, 2560, 1440, 144, 1);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) => ValueTask.FromResult<IAsyncDisposable>(new Noop());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
        {
            if (keys == KeyMask.M) MapTaps++;
            return Task.CompletedTask;
        }
        public Task ClickAsync(Uv target, CancellationToken ct) { clicks.Add(target); return Task.CompletedTask; }
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => Task.CompletedTask;
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => Task.FromResult(0);
        public Task ReleaseAsync() => Task.CompletedTask;
        private sealed class Noop : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class QueueFrameSource(params string[] paths) : ICaptureFrameSource
    {
        private readonly Queue<string> _q = new(paths);
        private string _last = paths[^1];
        private int _i;
        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            string p = _q.Count > 0 ? _q.Dequeue() : _last;
            _last = p;
            var mat = Cv2.ImRead(p, ImreadModes.Color);
            var vp = new NormalizedViewport(0, 0, mat.Width, mat.Height, 144, 1);
            return ValueTask.FromResult<CapturedFrame?>(new CapturedFrame(mat, vp, _i * 100L, _i * 100L + 10, $"q-{_i++}"));
        }
    }

    private sealed class MinimalIslandGrid(MapKey key, Atlas atlas) : INavGridProvider
    {
        public MapMetadata Metadata { get; } = new(key, new GridSpec(208, 192, 0.6, 0.6, 0), atlas,
            new Anchor("entrance", new GridPoint(8, 7), 0, 0, 0, 0.45), ImmutableArray<Anchor>.Empty, true, true);
        public IEnumerable<NavCell> Cells => [];
        public bool TryGet(CellId id, out NavCell cell)
        {
            cell = new NavCell(id, 0, Region.OpenArea, Surface.Clear, 1.0, 0, null, null, null);
            return id.Col is >= 0 and < 208 && id.Row is >= 0 and < 192 && id.Layer == 0;
        }
        public ImmutableArray<NavCell> At(int col, int row) => TryGet(new CellId(col, row, 0), out var c) ? [c] : [];
        public ImmutableArray<NavEdge> EdgesFrom(CellId from) => [];
    }
}
