using System.Collections.Frozen;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.AutoInstrument.Skins;

public sealed class InstrumentSkinRepository(AppPathResolver paths, IConfigService config,
    InstrumentSkinPackageValidator validator, InstrumentSkinAssetCache cache, ReferenceSkinCatalog references)
{
    private static readonly Size BackgroundSize = new(1920, 1080);
    private static readonly Size SpriteSize = new(512, 512);
    internal InstrumentSkinPackageValidator PackageValidator => validator;
    public string SkinsDirectory => paths.DataPath(config.Config.AutoInstrument.SkinDirectory);

    private IEnumerable<string> SkinSearchDirectories()
    {
        string primary = SkinsDirectory;
        yield return primary;
        string legacyUpdaterDir = paths.DataPath("music-skins");
        if (!string.Equals(primary, legacyUpdaterDir, StringComparison.OrdinalIgnoreCase))
            yield return legacyUpdaterDir;
    }

    public IReadOnlyList<InstrumentSkinInfo> Browse()
    {
        var defaultDef = references.Find(InstrumentSkin.DefaultId);
        var list = new List<InstrumentSkinInfo>
        {
            new(
                InstrumentSkin.DefaultId,
                defaultDef?.DisplayName,
                Author: "Built-in",
                IsBuiltIn: true,
                Character: defaultDef?.Character,
                Region: defaultDef?.Region,
                DescriptionLocalizationKey: "AutoInstrument.Skin.ReferenceDescription",
                PreviewImagePath: ResolveReferenceAssetPath(defaultDef?.PreviewTexture),
                AccentPrimary: defaultDef?.Accent.Primary is > 0 ? defaultDef.Accent.Primary : 0x75E0CB,
                AccentSecondary: defaultDef?.Accent.Secondary is > 0 ? defaultDef.Accent.Secondary : 0xD1F790,
                Backdrop: defaultDef?.Backdrop is > 0 ? defaultDef.Backdrop : 0x12313A)
        };

        foreach (var definition in references.Definitions)
        {
            string id = ReferenceSkinCatalog.GetSelectionId(definition);
            if (id == InstrumentSkin.DefaultId || definition.NoteTextures.Count < 2 ||
                ResolveReferenceAssetPath(definition.NoteTextures[0]) is null)
                continue;
            list.Add(new(
                id,
                definition.DisplayName,
                Author: "Built-in",
                IsBuiltIn: true,
                Character: definition.Character,
                Region: definition.Region,
                DescriptionLocalizationKey: "AutoInstrument.Skin.ReferenceDescription",
                PreviewImagePath: ResolveReferenceAssetPath(definition.PreviewTexture),
                AccentPrimary: definition.Accent.Primary is > 0 ? definition.Accent.Primary : 0x75E0CB,
                AccentSecondary: definition.Accent.Secondary is > 0 ? definition.Accent.Secondary : 0xD1F790,
                Backdrop: definition.Backdrop is > 0 ? definition.Backdrop : 0x12313A));
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in SkinSearchDirectories())
        {
            if (!Directory.Exists(root))
                continue;
            InstrumentSkinPackageValidator.RejectReparsePoints(root);
            foreach (string directory in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
            {
                string id = Path.GetFileName(directory);
                if (id.StartsWith('.') || id.Equals("assets", StringComparison.OrdinalIgnoreCase) || !seenIds.Add(id))
                    continue;
                try
                {
                    if (File.Exists(Path.Combine(directory, "skin.json")))
                    {
                        var manifest = validator.ReadManifest(directory, id);
                        string? previewPath = null;
                        if (!string.IsNullOrWhiteSpace(manifest.Preview))
                        {
                            string resolved = InstrumentSkinPackageValidator.ResolvePath(directory, manifest.Preview);
                            if (File.Exists(resolved))
                                previewPath = resolved;
                        }

                        var palette = ToPalette(manifest.Colors);
                        list.Add(new(
                            id,
                            manifest.DisplayName,
                            manifest.Author,
                            IsBuiltIn: false,
                            Character: null,
                            RegionLocalizationKey: "AutoInstrument.Skin.CustomRegion",
                            DescriptionLocalizationKey: manifest.Author is { Length: > 0 }
                                ? "AutoInstrument.Skin.AuthorDescription" : "AutoInstrument.Skin.ImportedDescription",
                            PreviewImagePath: previewPath,
                            AccentPrimary: ToRGB(palette.Primary),
                            AccentSecondary: ToRGB(palette.Secondary),
                            Backdrop: ToRGB(palette.Background)));
                    }
                    else if (File.Exists(Path.Combine(directory, "theme.json")))
                    {
                        var theme = validator.ReadThemeDefinition(directory, id);
                        string? previewPath = ResolvePluginAssetPath(directory, theme.PreviewTexture);
                        list.Add(new(
                            id,
                            theme.DisplayName,
                            Author: null,
                            IsBuiltIn: false,
                            Character: theme.Character,
                            Region: theme.Region,
                            RegionLocalizationKey: string.IsNullOrWhiteSpace(theme.Region) ? "AutoInstrument.Skin.CustomRegion" : null,
                            DescriptionLocalizationKey: "AutoInstrument.Skin.ImportedDescription",
                            PreviewImagePath: previewPath,
                            AccentPrimary: theme.Accent.Primary is > 0 ? theme.Accent.Primary : 0x75E0CB,
                            AccentSecondary: theme.Accent.Secondary is > 0 ? theme.Accent.Secondary : 0xD1F790,
                            Backdrop: theme.Backdrop is > 0 ? theme.Backdrop : 0x12313A));
                    }
                }
                catch (Exception error) when (IsResourceError(error))
                {
                    Trace.TraceWarning("AutoInstrument.SkinMetadataSkipped ErrorType={0}", error.GetType().Name);
                }
            }
        }

        return list.AsReadOnly();
    }

    public InstrumentSkinLoadResult Load(string? id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        id = string.IsNullOrWhiteSpace(id) ? InstrumentSkin.DefaultId : id.Trim();
        if (id.Equals(InstrumentSkin.DefaultId, StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
        {
            var reference = references.Find(id);
            if (reference is null)
                return new(id, InstrumentSkin.Default, InstrumentSkinLoadCode.AssetUnavailable);
            try
            {
                return new(id, LoadReference(reference, token), InstrumentSkinLoadCode.Loaded);
            }
            catch (Exception error) when (IsResourceError(error))
            {
                Trace.TraceWarning("AutoInstrument.ReferenceSkinUnavailable ErrorType={0}", error.GetType().Name);
                return new(id, InstrumentSkin.Default, InstrumentSkinLoadCode.AssetUnavailable);
            }
        }

        try
        {
            InstrumentSkinPackageValidator.ValidateId(id);
            string? directory = null;
            foreach (string root in SkinSearchDirectories())
            {
                if (!Directory.Exists(root))
                    continue;
                InstrumentSkinPackageValidator.RejectReparsePoints(root);
                string candidate = Path.Combine(root, id);
                if (Directory.Exists(candidate))
                {
                    directory = candidate;
                    break;
                }
            }
            if (directory is null)
                return new(id, InstrumentSkin.Default, InstrumentSkinLoadCode.Missing);

            if (!File.Exists(Path.Combine(directory, "skin.json")) &&
                File.Exists(Path.Combine(directory, "theme.json")))
            {
                var theme = validator.ValidateThemeDirectory(directory, id, token);
                return new(id, LoadReference(theme, token, pluginDirectory: directory, selectionIdOverride: theme.Id),
                    InstrumentSkinLoadCode.Loaded);
            }

            var manifest = validator.ValidateDirectory(directory, id, token);
            var textures = new Dictionary<InstrumentSkinTexture, InstrumentSkinAsset>();
            foreach (var (kind, relativePath) in GetTextures(manifest))
            {
                if (relativePath is null)
                    continue;
                string path = InstrumentSkinPackageValidator.ResolvePath(directory, relativePath);
                string relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
                textures[kind] = cache.Decode(path, manifest.ContentHashes[relative], GetMaximumSize(kind), token);
            }

            return new(id, new InstrumentSkin
            {
                Id = manifest.Id, DisplayName = manifest.DisplayName, Author = manifest.Author,
                Textures = textures.ToFrozenDictionary(), Palette = ToPalette(manifest.Colors),
                HitEffectDurationMs = manifest.Effects?.HitEffectDurationMs ?? 280,
                HitEffectScale = manifest.Effects?.HitEffectScale ?? 1
            }, InstrumentSkinLoadCode.Loaded);
        }
        catch (Exception error) when (IsResourceError(error))
        {
            Trace.TraceWarning("AutoInstrument.SkinPackageUnavailable ErrorType={0}", error.GetType().Name);
            return new(id, InstrumentSkin.Default, InstrumentSkinLoadCode.InvalidPackage);
        }
    }

    private string? ResolveReferenceAssetPath(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return null;
        try
        {
            string bundled = InstrumentSkinPackageValidator.ResolvePath(references.AssetDirectory, relative);
            if (File.Exists(bundled))
                return bundled;
            foreach (string root in SkinSearchDirectories())
            {
                if (!Directory.Exists(root))
                    continue;
                string external = InstrumentSkinPackageValidator.ResolvePath(root, relative);
                if (File.Exists(external))
                    return external;
            }
        }
        catch (Exception error) when (IsResourceError(error))
        {
            // Ignore malformed paths.
        }
        return null;
    }

    private string? ResolvePluginAssetPath(string pluginDirectory, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
            return null;
        try
        {
            string local = InstrumentSkinPackageValidator.ResolvePath(pluginDirectory, relative);
            if (File.Exists(local))
                return local;
        }
        catch (Exception error) when (IsResourceError(error))
        {
            // Ignore malformed paths.
        }
        return ResolveReferenceAssetPath(relative);
    }

    private InstrumentSkin LoadReference(ReferenceSkinDefinition definition, CancellationToken token,
        string? pluginDirectory = null, string? selectionIdOverride = null)
    {
        string id = selectionIdOverride ?? ReferenceSkinCatalog.GetSelectionId(definition);
        if (definition.NoteTextures.Count < 2)
            throw new InvalidDataException("AutoInstrument.Skin.ReferenceNotesMissing");

        var assets = new Dictionary<string, InstrumentSkinAsset>(StringComparer.Ordinal);
        InstrumentSkinAsset? Read(string? name, Size maximum, bool optional = false)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            string? path = pluginDirectory is not null
                ? ResolvePluginAssetPath(pluginDirectory, name)
                : ResolveReferenceAssetPath(name);
            if (path is null)
            {
                if (optional)
                    return null;
                throw new FileNotFoundException("AutoInstrument.Skin.AssetMissing", name);
            }
            if (!assets.TryGetValue(name, out var asset))
            {
                try
                {
                    asset = cache.Decode(path, null, maximum, token);
                    assets.Add(name, asset);
                }
                catch (Exception error) when (optional && IsResourceError(error))
                {
                    Trace.TraceWarning("AutoInstrument.SkinOptionalAssetSkipped Asset={0} ErrorType={1}",
                        name, error.GetType().Name);
                    return null;
                }
            }
            return asset;
        }

        var textures = new Dictionary<InstrumentSkinTexture, InstrumentSkinAsset>();
        Add(InstrumentSkinTexture.NoteHold, definition.NoteTextures[0]);
        Add(InstrumentSkinTexture.NoteTap, definition.NoteTextures[1]);
        Add(InstrumentSkinTexture.NotePoint, definition.JudgePointTexture, optional: true);
        Add(InstrumentSkinTexture.Preview, definition.PreviewTexture, optional: true);
        foreach (var background in definition.Background)
        {
            Read(background.URL, BackgroundSize, optional: true);
            Read(background.Fit.WingURL, BackgroundSize, optional: true);
            Read(background.Fit.RightURL, BackgroundSize, optional: true);
        }

        // Atlas coordinates are defined in encoded pixels. Only decode actively rendered hit/hold atlases.
        var atlasSize = new Size(validator.Limits.MaxImageDimension, validator.Limits.MaxImageDimension);
        Read(definition.Hit.URL, atlasSize, optional: true);
        Read(definition.Hit.AdditiveURL, atlasSize, optional: true);
        if (definition.HoldProfile is { } hold)
        {
            Read(hold.NormalURL, atlasSize, optional: true);
            Read(hold.AdditiveURL, atlasSize, optional: true);
        }
        foreach (var style in definition.HoldStyles)
            Read(style.Texture, SpriteSize, optional: true);
        foreach (var name in Rendering.NahidaHoldParticles.RequiredTextureNames)
            Read(Rendering.NahidaHoldParticles.AssetRelativePath(name), SpriteSize, optional: true);

        var palette = new InstrumentSkinPalette
        {
            Primary = FromRGB(definition.Accent.Primary), Secondary = FromRGB(definition.Accent.Secondary),
            Hold = FromRGB(definition.HoldColor ?? definition.Accent.Primary),
            Background = FromRGB(definition.Backdrop, 64)
        };
        return new()
        {
            Id = id, DisplayName = definition.DisplayName, Palette = palette,
            Textures = textures.ToFrozenDictionary(), Reference = new(definition, assets.ToFrozenDictionary(StringComparer.Ordinal)),
            HitEffectDurationMs = Math.Max(280, definition.Hit.DurationMs)
        };

        void Add(InstrumentSkinTexture kind, string? name, bool optional = false)
        {
            if (Read(name, GetMaximumSize(kind), optional) is { } texture)
                textures[kind] = texture;
        }
    }

    private static InstrumentSkinPalette ToPalette(InstrumentSkinColors? colors)
    {
        var defaults = InstrumentSkin.Default.Palette;
        return colors is null ? defaults : new()
        {
            Primary = InstrumentSkinColor.Parse(colors.PrimaryAccent, defaults.Primary),
            Secondary = InstrumentSkinColor.Parse(colors.SecondaryAccent, defaults.Secondary),
            Hold = InstrumentSkinColor.Parse(colors.HoldColor, defaults.Hold),
            Background = InstrumentSkinColor.Parse(colors.TrackBackground, defaults.Background),
            LaneGuide = InstrumentSkinColor.Parse(colors.LaneGuide, defaults.LaneGuide),
            CenterGuide = InstrumentSkinColor.Parse(colors.CenterGuide, defaults.CenterGuide),
            StrikeLine = InstrumentSkinColor.Parse(colors.JudgementLine, defaults.StrikeLine),
            KeyLabel = InstrumentSkinColor.Parse(colors.KeyLabel, defaults.KeyLabel),
            AutoGlow = InstrumentSkinColor.Parse(colors.KeyAutoGlow, defaults.AutoGlow),
            ManualGlow = InstrumentSkinColor.Parse(colors.KeyManualGlow, defaults.ManualGlow)
        };
    }

    internal static (InstrumentSkinTexture Kind, string? Path)[] GetTextures(InstrumentSkinManifest manifest) =>
    [
        (InstrumentSkinTexture.NoteTap, manifest.Textures?.NoteTap), (InstrumentSkinTexture.NoteHold, manifest.Textures?.NoteHold),
        (InstrumentSkinTexture.NotePoint, manifest.Textures?.NotePoint), (InstrumentSkinTexture.Background, manifest.Textures?.Background),
        (InstrumentSkinTexture.BackgroundGradient, manifest.Textures?.BackgroundGradient),
        (InstrumentSkinTexture.BackgroundArch, manifest.Textures?.BackgroundArch),
        (InstrumentSkinTexture.BackgroundWing, manifest.Textures?.BackgroundWing),
        (InstrumentSkinTexture.HoldBeam, manifest.Textures?.HoldBeam), (InstrumentSkinTexture.HitFlower, manifest.Effects?.HitFlower),
        (InstrumentSkinTexture.HitShockwave, manifest.Effects?.HitShockwave), (InstrumentSkinTexture.HitSpark, manifest.Effects?.HitSpark),
        (InstrumentSkinTexture.HitRay, manifest.Effects?.HitRay), (InstrumentSkinTexture.Preview, manifest.Preview)
    ];

    private static Size GetMaximumSize(InstrumentSkinTexture kind) => kind is InstrumentSkinTexture.Background or
        InstrumentSkinTexture.BackgroundGradient or InstrumentSkinTexture.BackgroundArch or InstrumentSkinTexture.BackgroundWing
        ? BackgroundSize : SpriteSize;

    private static Color FromRGB(uint value, byte alpha = 255) =>
        Color.FromArgb(alpha, (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static uint ToRGB(Color color) => ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    private static bool IsResourceError(Exception error) =>
        error is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or JsonException or ExternalException;
}
