using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Core.Config;

public interface IConfigService
{
    AppConfig Config { get; }
    void Save(AppConfig config);
    AppConfig Update(Func<AppConfig, AppConfig> update);
    void Reload();
}

public sealed class ConfigService : IConfigService
{
    private static readonly JsonSerializerOptions JSONOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<AutoPickTriggerMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<CaptureMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<UITheme>(allowIntegerValues: false),
            new JsonStringEnumConverter<GameClientRegion>(allowIntegerValues: false),
            new JsonStringEnumConverter<FishingPatrolMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<FishingPatrolPlannerMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<FishingShadowPreference>(allowIntegerValues: false),
            new JsonStringEnumConverter<NameplateColor>(allowIntegerValues: false),
            new JsonStringEnumConverter<MinimapBaseLayer>(allowIntegerValues: false),
            new JsonStringEnumConverter<MinimapViewMode>(allowIntegerValues: false),
            new JsonStringEnumConverter<InstrumentInputMode>(allowIntegerValues: true),
            new JsonStringEnumConverter<InstrumentPlaybackMode>(allowIntegerValues: true)
        }
    };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly AppPathResolver? _paths;
    private readonly IConfigMigration[] _migrations;
    private JsonObject? _profileOverrides;
    private AppDataSnapshot? _profileSnapshot;
    private AppConfig _config;

    public ConfigService() : this(new AppPathResolver()) { }

    public ConfigService(AppPathResolver paths)
        : this((paths ?? throw new ArgumentNullException(nameof(paths))).ConfigFilePath,
            paths: paths) { }

    internal ConfigService(string path, IEnumerable<IConfigMigration>? migrations = null, AppPathResolver? paths = null)
    {
        _path = path;
        _paths = paths;
        _migrations = (migrations ?? [new LegacyStaminaMigration(), new LegacyClientProfileMigration(),
            new AutoInstrumentMigration(), new LegacyHotkeyMigration(), new BlueprintGuideMigration()])
            .OrderBy(migration => migration.FromVersion).ToArray();
        _config = ReadConfig();
    }

    public AppConfig Config
    {
        get
        {
            if (_paths is not null && !ReferenceEquals(Volatile.Read(ref _profileSnapshot), _paths.GetDataSnapshot()))
            {
                lock (_gate)
                {
                    var snapshot = _paths.GetDataSnapshot();
                    if (!ReferenceEquals(_profileSnapshot, snapshot))
                    {
                        Volatile.Write(ref _config, _config with
                        {
                            ClientProfiles = ReadClientProfiles(_profileOverrides, ReadProfileDefaults(snapshot))
                        });
                        Volatile.Write(ref _profileSnapshot, snapshot);
                    }
                }
            }
            return Volatile.Read(ref _config);
        }
    }

    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            Persist(config);
        }
    }

    /// <summary>Applies and persists an edit against the current snapshot under the write lock.</summary>
    public AppConfig Update(Func<AppConfig, AppConfig> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_gate)
        {
            return Persist(update(Config) ?? throw new InvalidOperationException("The configuration edit returned null."));
        }
    }

    public void Reload()
    {
        lock (_gate)
        {
            Volatile.Write(ref _config, ReadConfig());
        }
    }

    private AppConfig ReadConfig()
    {
        JsonObject document;
        try
        {
            using var file = File.OpenRead(_path);
            document = JsonSerializer.Deserialize<JsonObject>(file, JSONOptions)
                ?? throw new JsonException("The configuration must be a JSON object.");
        }
        catch (FileNotFoundException)
        {
            return Decode(new JsonObject());
        }
        catch (DirectoryNotFoundException)
        {
            return Decode(new JsonObject());
        }

        return Decode(document, Migrate(document));
    }

    private AppConfig Decode(JsonObject document, bool persistMigration = false)
    {
        var config = WithDefaults(document.Deserialize<AppConfig>(JSONOptions)!);
        var overrides = document[nameof(AppConfig.ClientProfiles)] as JsonObject;
        var snapshot = _paths?.GetDataSnapshot(refresh: true);
        config = config with { ClientProfiles = ReadClientProfiles(overrides, ReadProfileDefaults(snapshot)) };
        if (persistMigration)
            WriteDocument(document);
        _profileOverrides = overrides;
        Volatile.Write(ref _profileSnapshot, snapshot);
        return config;
    }

    private static GameClientProfiles ReadClientProfiles(JsonObject? overrides, JsonObject? defaults)
    {
        var profiles = (JsonObject?)overrides?.DeepClone();
        if (profiles is null)
            profiles = defaults;
        else if (defaults is not null)
            FillMissing(profiles, defaults);
        var effective = (profiles?.Deserialize<GameClientProfiles>(JSONOptions) ?? new()).WithDefaults();
        return effective with { EditBaseline = effective };
    }

    private static JsonObject? ReadProfileDefaults(AppDataSnapshot? snapshot)
    {
        if (snapshot is null)
            return null;
        try
        {
            using var stream = new FileStream(snapshot.AssetPath("Data/game-client-profiles.json"),
                FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var defaults = JsonSerializer.Deserialize<JsonObject>(stream, JSONOptions);
            _ = defaults?.Deserialize<GameClientProfiles>(JSONOptions);
            return defaults;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("GameClientProfile.DefaultsUnavailable ErrorType={0}", error.GetType().Name);
            return null;
        }
    }

    private static void ApplyProfileEdits(JsonObject overrides, JsonObject before, JsonObject after, JsonObject defaults)
    {
        foreach (var (name, value) in after)
        {
            if (JsonNode.DeepEquals(before[name], value))
                continue;
            if (value is JsonObject edited && before[name] is JsonObject previous && defaults[name] is JsonObject inherited)
            {
                var nested = overrides[name] as JsonObject ?? new JsonObject(overrides.Options);
                ApplyProfileEdits(nested, previous, edited, inherited);
                if (nested.Count == 0)
                    overrides.Remove(name);
                else if (nested.Parent is null)
                    overrides[name] = nested;
            }
            else if (value is null || JsonNode.DeepEquals(value, defaults[name]))
            {
                overrides.Remove(name);
            }
            else
            {
                overrides[name] = value.DeepClone();
            }
        }
    }

    private static void FillMissing(JsonObject user, JsonObject defaults)
    {
        foreach (var (name, value) in defaults)
        {
            if (user[name] is null)
                user[name] = value?.DeepClone();
            else if (user[name] is JsonObject nested && value is JsonObject nestedDefaults)
                FillMissing(nested, nestedDefaults);
        }
    }

    private bool Migrate(JsonObject document)
    {
        const string versionKey = nameof(AppConfig.SchemaVersion);
        int version = 0;
        if (document.TryGetPropertyValue(versionKey, out var node) &&
            (node is not JsonValue value || !value.TryGetValue(out version) ||
             version < 0 || version > AppConfig.CurrentSchemaVersion))
        {
            throw new JsonException("Unsupported configuration schema version.");
        }

        bool migrated = version < AppConfig.CurrentSchemaVersion;
        foreach (var migration in _migrations)
        {
            if (migration.FromVersion == version && version < AppConfig.CurrentSchemaVersion)
            {
                migration.Migrate(document);
                document[versionKey] = ++version;
            }
        }

        if (version != AppConfig.CurrentSchemaVersion)
        {
            throw new JsonException($"Missing configuration migration from schema version {version}.");
        }
        if (NormalizeLegacyEnums(document))
            migrated = true;
        return migrated;
    }

    private static bool NormalizeLegacyEnums(JsonObject document) =>
        NormalizeObjectEnums(document, typeof(AppConfig));

    private static bool NormalizeObjectEnums(JsonObject obj, Type targetType)
    {
        bool changed = false;
        foreach (var prop in targetType.GetProperties())
        {
            if (!obj.TryGetPropertyValue(prop.Name, out var node) || node is null)
                continue;
            var propType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (propType.IsEnum)
            {
                if (node is JsonValue jv && jv.TryGetValue(out string? raw) &&
                    !string.IsNullOrWhiteSpace(raw) && Enum.TryParse(propType, raw, ignoreCase: true, out _))
                {
                    continue;
                }

                // Migrate valid integer enum values written by older builds to canonical string names
                // instead of silently discarding the user's saved selection.
                if (node is JsonValue intNode && intNode.TryGetValue(out int intVal) && Enum.IsDefined(propType, intVal) &&
                    Enum.GetName(propType, intVal) is { } canonicalName)
                {
                    obj[prop.Name] = canonicalName;
                    changed = true;
                    continue;
                }

                if (propType == typeof(CaptureMode) && node is JsonValue jv2 && jv2.TryGetValue(out string? rawMode))
                {
                    obj[prop.Name] = rawMode.Equals("BitBlt", StringComparison.OrdinalIgnoreCase)
                        ? nameof(CaptureMode.PrintWindow)
                        : nameof(CaptureMode.WGC);
                }
                else
                {
                    obj.Remove(prop.Name);
                }
                changed = true;
            }
            else if (node is JsonObject child && propType.IsClass && propType != typeof(string))
            {
                if (NormalizeObjectEnums(child, propType))
                    changed = true;
            }
        }
        return changed;
    }

    private AppConfig Persist(AppConfig config)
    {
        if (config.SchemaVersion != AppConfig.CurrentSchemaVersion)
        {
            throw new JsonException("Only the current configuration schema can be saved.");
        }

        var snapshot = _paths?.GetDataSnapshot(refresh: true);
        var defaults = ReadProfileDefaults(snapshot);
        var shipped = ReadClientProfiles(null, defaults);
        var editable = (config.ClientProfiles ?? new()).WithDefaults(shipped);
        config = WithDefaults(config) with { ClientProfiles = editable };
        string profilesKey = nameof(AppConfig.ClientProfiles);
        var document = JsonSerializer.SerializeToNode(config, JSONOptions)!.AsObject();
        if (config.Update == new UpdateConfig())
            document.Remove(nameof(AppConfig.Update));
        var baseline = editable.EditBaseline ?? _config.ClientProfiles;
        var overrides = (JsonObject?)_profileOverrides?.DeepClone() ?? new(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        if (editable != baseline)
        {
            ApplyProfileEdits(overrides, JsonSerializer.SerializeToNode(baseline, JSONOptions)!.AsObject(),
                document[profilesKey]!.AsObject(),
                JsonSerializer.SerializeToNode(shipped, JSONOptions)!.AsObject());
        }
        document[profilesKey] = overrides;
        config = config with { ClientProfiles = ReadClientProfiles(overrides, defaults) };

        WriteDocument(document);
        _profileOverrides = overrides;
        Volatile.Write(ref _config, config);
        Volatile.Write(ref _profileSnapshot, snapshot);
        return config;
    }

    private void WriteDocument(JsonObject document)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, document, JSONOptions);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static AppConfig WithDefaults(AppConfig config) => config with
    {
        General = config.General ?? new(),
        AutoFishing = config.AutoFishing ?? new(),
        AutoPick = config.AutoPick ?? new(),
        AutoDialogue = config.AutoDialogue ?? new(),
        Beachcombing = config.Beachcombing ?? new(),
        BugCatching = config.BugCatching ?? new(),
        RhythmGame = config.RhythmGame ?? new(),
        MapScanner = config.MapScanner ?? new(),
        AutoInstrument = (config.AutoInstrument ?? new()).Sanitize(),
        Market = config.Market ?? new(),
        Update = config.Update ?? new(),
        Hotkey = config.Hotkey is { } hotkey ? hotkey with
        {
            ModuleBindings = hotkey.ModuleBindings is { Count: > 0 } bindings
                ? System.Collections.Immutable.ImmutableDictionary.CreateRange(StringComparer.Ordinal, bindings)
                : null
        } : new(),
        Stamina = config.Stamina is { } stamina ? stamina with
        {
            AutoEatDelayMs = Math.Clamp(stamina.AutoEatDelayMs, 0, 30_000),
            EatCooldownMs = Math.Max(stamina.EatCooldownMs, 1_000)
        } : new(),
        Navigation = config.Navigation ?? new(),
        Minimap = (config.Minimap ?? new()).Sanitize(),
        ClientProfiles = (config.ClientProfiles ?? new()).WithDefaults(),
        GameKeys = config.GameKeys ?? new(),
        VisionModels = SanitizeVisionModels(config.VisionModels)
    };

    private static IReadOnlyDictionary<string, string>? SanitizeVisionModels(IReadOnlyDictionary<string, string>? models)
    {
        if (models is null || models.Count == 0)
            return null;
        var builder = System.Collections.Immutable.ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in models)
        {
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                builder[key.Trim()] = Path.GetFileName(value.Trim());
        }
        return builder.Count > 0 ? builder.ToImmutable() : null;
    }
}

