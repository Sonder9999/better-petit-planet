namespace BetterPetitPlanet.AutoInstrument.Skins;

public sealed record ReferenceSkinDefinition
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string? Character { get; init; }
    public string? Region { get; init; }
    public string? PreviewTexture { get; init; }
    public uint Backdrop { get; init; }
    public ReferenceAccent Accent { get; init; } = new();
    public uint? HoldColor { get; init; }
    public IReadOnlyList<string> NoteTextures { get; init; } = [];
    public string JudgePointTexture { get; init; } = "";
    public IReadOnlyList<ReferenceBackgroundLayer> Background { get; init; } = [];
    public ReferenceHitAnimation Hit { get; init; } = new();
    public IReadOnlyDictionary<string, ReferenceHitAnimation> Variants { get; init; } =
        new Dictionary<string, ReferenceHitAnimation>();
    public ReferenceHoldProfile? HoldProfile { get; init; }
    public IReadOnlyList<ReferenceParticleStyle> HoldStyles { get; init; } = [];
}

public sealed record ReferenceAccent(uint Primary = 0, uint Secondary = 0);

public sealed record ReferenceBackgroundLayer
{
    public string URL { get; init; } = "";
    public ReferenceLayerFit Fit { get; init; } = new();
    public double Alpha { get; init; } = 1;
    public string Blend { get; init; } = "normal";
    public uint Tint { get; init; } = 0xffffff;
}

public sealed record ReferenceLayerFit
{
    public string Kind { get; init; } = "stretch";
    public double Scale { get; init; } = 1;
    public double BottomOffsetPx { get; init; }
    public double TopOffsetPx { get; init; }
    public double EdgeOffsetPx { get; init; }
    public double? CenterOffsetPx { get; init; }
    public double TopRatio { get; init; }
    public string YAnchor { get; init; } = "bottom";
    public string? WingURL { get; init; }
    public string? RightURL { get; init; }
}

public sealed record ReferenceHitAnimation
{
    public string URL { get; init; } = "";
    public string? AdditiveURL { get; init; }
    public int FrameSize { get; init; }
    public int Columns { get; init; }
    public int FrameCount { get; init; }
    public double FPS { get; init; }
    public double DisplaySize { get; init; }
    public double DurationMs => FPS > 0 ? FrameCount * 1000.0 / FPS : 0;

    public int FrameAt(double ageMs) => !double.IsFinite(ageMs) || ageMs < 0 || ageMs >= DurationMs
        ? -1 : Math.Min(FrameCount - 1, (int)(ageMs * FPS / 1000));
}

public sealed record ReferenceParticleStyle
{
    public string Texture { get; init; } = "";
    public double Size { get; init; }
    public double LifeMs { get; init; }
    public double IntervalMs { get; init; }
    public double Opacity { get; init; }
    public uint Color { get; init; }
    public string Motion { get; init; } = "";
    public string Blend { get; init; } = "normal";
}

public sealed record InstrumentSkinReference(ReferenceSkinDefinition Definition,
    IReadOnlyDictionary<string, InstrumentSkinAsset> Assets);
