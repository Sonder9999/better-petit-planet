using System.Numerics;
using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.AutoInstrument.Rendering;

public readonly record struct InstrumentPlayfieldGeometry
{
    private readonly float _regionLeft;
    private readonly float _regionTop;
    private readonly float _regionWidth;
    private readonly float _regionHeight;
    private readonly float _laneBaseX;
    private readonly float _laneScale;

    public InstrumentPlayfieldGeometry(float widthDIP, float heightDIP, InstrumentOverlayLayoutConfig? layout = null)
    {
        if (widthDIP <= 0 || heightDIP <= 0)
        {
            Scale = 0;
            return;
        }

        var safeLayout = (layout ?? new InstrumentOverlayLayoutConfig()).Sanitize();
        if (safeLayout.IsDefault)
        {
            Scale = MathF.Min(widthDIP / InstrumentCoordinateService.ReferenceWidth,
                heightDIP / InstrumentCoordinateService.ReferenceHeight);
            _laneScale = Scale;
            _laneBaseX = (widthDIP - InstrumentCoordinateService.ReferenceWidth * Scale) / 2f;
            float top = heightDIP - InstrumentCoordinateService.ReferenceHeight * Scale;
            _regionLeft = _laneBaseX + (InstrumentCoordinateService.ReferenceLaneX(InstrumentLane.A) - 227f / 2f) * Scale;
            _regionWidth = (InstrumentCoordinateService.ReferenceLaneX(InstrumentLane.L) -
                            InstrumentCoordinateService.ReferenceLaneX(InstrumentLane.A) + 227f) * Scale;
            _regionTop = top + 60f * Scale;
            StrikeY = top + InstrumentCoordinateService.ReferenceStrikeY * Scale;
            _regionHeight = Math.Max(1f, Math.Min(heightDIP, StrikeY + 120f * Scale) - _regionTop);
            SpawnY = _regionTop;
            return;
        }

        _regionLeft = (float)(safeLayout.X * widthDIP);
        _regionTop = (float)(safeLayout.Y * heightDIP);
        _regionWidth = Math.Max(1f, (float)(safeLayout.Width * widthDIP));
        _regionHeight = Math.Max(1f, (float)(safeLayout.Height * heightDIP));

        float baseScale = MathF.Min(_regionWidth / InstrumentCoordinateService.ReferenceWidth,
            _regionHeight / InstrumentCoordinateService.ReferenceHeight);
        Scale = baseScale * (float)safeLayout.Scale;
        _laneScale = baseScale;
        _laneBaseX = _regionLeft + (_regionWidth - InstrumentCoordinateService.ReferenceWidth * _laneScale) / 2f;

        SpawnY = _regionTop + 28f * baseScale;
        StrikeY = _regionTop + _regionHeight * (float)safeLayout.JudgementLine;
        if (StrikeY <= SpawnY + 20f)
            StrikeY = _regionTop + _regionHeight * 0.85f;
    }

    public float Scale { get; }
    public float SpawnY { get; }
    public float StrikeY { get; }
    public float PlayfieldLeft => _regionLeft;
    public float PlayfieldTop => _regionTop;
    public float PlayfieldRight => _regionLeft + _regionWidth;
    public float PlayfieldBottom => _regionTop + _regionHeight;
    public float NoteRadius => 43f * Scale;
    public float LaneSpacing => 227f * _laneScale;

    public float GetLaneX(InstrumentLane lane) => _laneBaseX + InstrumentCoordinateService.ReferenceLaneX(lane) * _laneScale;

    public Vector2 GetStrikePoint(InstrumentLane lane) => new(GetLaneX(lane), StrikeY);

    public float GetNoteY(double timeMs, double positionMs, double travelMs) =>
        StrikeY - (StrikeY - SpawnY) * (float)Math.Clamp((timeMs - positionMs) / travelMs, 0, 1);
}

public sealed record InstrumentRenderStyle(
    double NoteTravelTimeMs,
    int VisualOffsetMs,
    InstrumentOverlayLayoutConfig Layout,
    InstrumentOverlayEffectsConfig Effects,
    IReadOnlyList<string> KeyLabels)
{
    public static IReadOnlyList<string> DefaultKeyLabels { get; } = ["A", "S", "D", "F", "J", "K", "L"];

    public static InstrumentRenderStyle Default { get; } = new(
        1200, 0, new InstrumentOverlayLayoutConfig(), new InstrumentOverlayEffectsConfig(), DefaultKeyLabels);

    public InstrumentRenderStyle(double noteTravelTimeMs, int visualOffsetMs)
        : this(noteTravelTimeMs, visualOffsetMs, new InstrumentOverlayLayoutConfig(), new InstrumentOverlayEffectsConfig(), DefaultKeyLabels)
    {
    }

    public static InstrumentRenderStyle FromConfig(AutoInstrumentConfig config, GameKeyBindings? bindings = null)
    {
        var safe = config.Sanitize();
        var labels = ResolveKeyLabels(bindings);
        return new(safe.NoteTravelTimeMs, safe.VisualOffsetMs, safe.Layout, safe.Effects, labels);
    }

    public static IReadOnlyList<string> ResolveKeyLabels(GameKeyBindings? bindings)
    {
        if (bindings is null)
            return DefaultKeyLabels;
        var labels = new string[7];
        for (int i = 0; i < 7; i++)
        {
            ushort vk = bindings.Resolve(InstrumentRegistry.GetAction((InstrumentLane)i));
            labels[i] = FormatVirtualKey(vk, DefaultKeyLabels[i]);
        }
        return labels;
    }

    private static string FormatVirtualKey(ushort vk, string fallback) => vk switch
    {
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        0xBA => ";",
        0xBC => ",",
        0xBE => ".",
        0xBF => "/",
        0xDB => "[",
        0xDD => "]",
        0x20 => "SPC",
        _ => fallback
    };

    public bool Equals(InstrumentRenderStyle? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;
        return NoteTravelTimeMs.Equals(other.NoteTravelTimeMs) &&
            VisualOffsetMs == other.VisualOffsetMs &&
            Layout == other.Layout &&
            Effects == other.Effects &&
            KeyLabels.SequenceEqual(other.KeyLabels);
    }

    public override int GetHashCode() =>
        HashCode.Combine(NoteTravelTimeMs, VisualOffsetMs, Layout, Effects, KeyLabels.Count);
}
