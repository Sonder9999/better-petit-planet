using System.Numerics;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.AutoInstrument.Skins;
using Vortice;
using Vortice.Direct2D1;

namespace BetterPetitPlanet.AutoInstrument.GPUOverlay;

internal sealed partial class GPUInstrumentDrawing
{
    private readonly HoldEffects?[] _heldEffects = new HoldEffects?[7];

    private void DrawReferenceHold(InstrumentSkinReference reference, InstrumentPlayfieldGeometry geometry,
        float designScale, PerformanceEvent note, double chartAgeMs, long timestamp, TimeProvider clock, float intensity)
    {
        int lane = (int)note.Lane;
        var state = _heldEffects[lane];
        if (state is null || state.NoteId != note.NoteId || clock.GetElapsedTime(state.Last, timestamp) > TimeSpan.FromSeconds(2))
        {
            var layers = reference.Definition.HoldProfile?.Layers.Take(64)
                .Select(layer => (layer, new ReferenceHoldEmission(layer))).ToArray() ?? [];
            _heldEffects[lane] = state = new(note.NoteId, timestamp, layers);
        }

        state.Last = timestamp;
        double age = Math.Max(0, chartAgeMs);
        var center = geometry.GetStrikePoint(note.Lane);
        var profile = reference.Definition.HoldProfile;
        var previousBlend = _context.PrimitiveBlend;
        var previousTransform = _context.Transform;
        try
        {
            if (profile is not null && (reference.Assets.ContainsKey(profile.NormalURL) || reference.Assets.ContainsKey(profile.AdditiveURL)))
            {
                double elapsed = clock.GetElapsedTime(state.Start, timestamp).TotalMilliseconds;
                foreach (var (layer, emission) in state.Layers)
                {
                    emission.Update(elapsed);
                    float radius = (float)layer.DisplaySize * designScale / 2f;
                    for (int slot = 0; slot < emission.Births.Count; slot++)
                    {
                        if (emission.Frame(slot) is not { } frame)
                            continue;
                        DrawFrame(profile.NormalURL, PrimitiveBlend.SourceOver, frame, radius);
                        DrawFrame(profile.AdditiveURL, PrimitiveBlend.Add, frame, radius);
                    }
                }
                return;
            }

            // Use exact 10-layer Nahida hold particle choreography when available.
            IReadOnlyList<HoldParticleStyle> particleStyles = reference.Definition.Id.Equals("nahida", StringComparison.OrdinalIgnoreCase)
                ? NahidaHoldParticles.Styles
                : reference.Definition.HoldStyles.Select(s => new HoldParticleStyle(
                    s.Texture, s.Size, s.LifeMs, s.IntervalMs, s.Opacity, s.Color, s.Motion, s.Blend == "add")).ToArray();

            for (int layerIndex = 0; layerIndex < particleStyles.Count; layerIndex++)
            {
                var pStyle = particleStyles[layerIndex];
                string assetKey = NahidaHoldParticles.AssetRelativePath(pStyle.Texture);
                if (!reference.Assets.TryGetValue(assetKey, out var asset))
                    continue;

                var bmp = GetTintedBitmap(asset, pStyle.Color);
                var targetBlend = pStyle.Additive ? PrimitiveBlend.Add : PrimitiveBlend.SourceOver;
                for (int slot = 0; slot < pStyle.Slots; slot++)
                {
                    var evaluated = NahidaHoldParticles.Evaluate(pStyle, lane, layerIndex, slot, age);
                    if (evaluated is null)
                        continue;

                    float alpha = (float)Math.Clamp(evaluated.Value.Alpha * intensity, 0, 1);
                    float half = (float)(evaluated.Value.Size * designScale / 2.0);
                    if (alpha <= 0.001f || half <= 0.5f)
                        continue;

                    float px = center.X + (float)(evaluated.Value.X * designScale);
                    float py = center.Y + (float)(evaluated.Value.Y * designScale);
                    var dest = new RawRectF(px - half, py - half, px + half, py + half);
                    if (_context.PrimitiveBlend != targetBlend)
                        _context.PrimitiveBlend = targetBlend;

                    if (Math.Abs(evaluated.Value.Rotation) > 1e-4)
                    {
                        _context.Transform = Matrix3x2.CreateRotation((float)evaluated.Value.Rotation, new(px, py)) * previousTransform;
                        _context.DrawBitmap(bmp, dest, alpha, InterpolationMode.Linear, null, null);
                        _context.Transform = previousTransform;
                    }
                    else
                    {
                        _context.DrawBitmap(bmp, dest, alpha, InterpolationMode.Linear, null, null);
                    }
                }
            }
        }
        finally
        {
            _context.PrimitiveBlend = previousBlend;
            _context.Transform = previousTransform;
        }

        void DrawFrame(string asset, PrimitiveBlend blend, int frame, float radius)
        {
            if (profile is null || !reference.Assets.TryGetValue(asset, out var atlas) ||
                !TryGetAtlasBounds(atlas, profile.FrameSize, profile.Columns, frame, out var source))
                return;
            _context.PrimitiveBlend = blend;
            DrawBitmap(atlas, Around(center, radius), intensity, source: source);
        }
    }

    private static bool TryGetAtlasBounds(InstrumentSkinAsset atlas, int cellSize, int columns, int frame,
        out RawRectF bounds)
    {
        bounds = default;
        if (cellSize <= 0 || columns <= 0 || columns > atlas.Width / cellSize || frame < 0 ||
            frame / columns >= atlas.Height / cellSize)
            return false;
        int x = frame % columns * cellSize, y = frame / columns * cellSize;
        bounds = new(x, y, x + cellSize, y + cellSize);
        return true;
    }

    private sealed record HoldEffects(string NoteId, long Start,
        (ReferenceHoldLayer Layer, ReferenceHoldEmission Emission)[] Layers)
    {
        public long Last { get; set; } = Start;
    }
}
