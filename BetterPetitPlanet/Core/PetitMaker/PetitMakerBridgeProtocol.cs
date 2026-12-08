using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterPetitPlanet.Core.PetitMaker;

/// <summary>
/// Canonical message type names for the BetterPetitPlanet <-> PetitMaker WebView2 JSON bridge.
/// </summary>
public static class PetitMakerBridgeMessageTypes
{
    // WPF -> PetitMaker
    public const string LoadSaveFile = "bpp:loadSaveFile";
    public const string SetViewMode = "bpp:setViewMode";
    public const string SetTheme = "bpp:setTheme";
    public const string ResetCamera = "bpp:resetCamera";
    public const string RequestSaveExport = "bpp:requestSaveExport";

    // PetitMaker -> WPF
    public const string Ready = "pm:ready";
    public const string SaveExported = "pm:saveExported";
    public const string MissingAssets = "pm:missingAssets";
    public const string Error = "pm:error";
}

/// <summary>
/// Envelope for every JSON message exchanged across <c>window.chrome.webview.postMessage</c>
/// and <c>CoreWebView2.PostWebMessageAsJson</c>.
/// </summary>
public sealed class PetitMakerBridgeEnvelope
{
    [JsonProperty("type")]
    public string Type { get; set; } = string.Empty;

    [JsonProperty("requestId", NullValueHandling = NullValueHandling.Ignore)]
    public string? RequestId { get; set; }

    [JsonProperty("timestamp")]
    public string Timestamp { get; set; } = DateTime.UtcNow.ToString("O");

    [JsonProperty("payload", NullValueHandling = NullValueHandling.Ignore)]
    public JToken? Payload { get; set; }
}

/// <summary>
/// Payload for <c>bpp:loadSaveFile</c> (WPF -> PetitMaker).
/// </summary>
public sealed class BppLoadSaveFilePayload
{
    [JsonProperty("saveJson")]
    public string SaveJson { get; set; } = string.Empty;

    [JsonProperty("viewMode", NullValueHandling = NullValueHandling.Ignore)]
    public string? ViewMode { get; set; }

    [JsonProperty("centerCamera")]
    public bool CenterCamera { get; set; } = true;

    [JsonProperty("source", NullValueHandling = NullValueHandling.Ignore)]
    public string? Source { get; set; }
}

/// <summary>
/// Layer visibility flags synchronized with <c>bpp:setViewMode</c>.
/// </summary>
public sealed class BppLayerVisibilityOptions
{
    [JsonProperty("terrain")]
    public bool Terrain { get; set; } = true;

    [JsonProperty("elevation")]
    public bool Elevation { get; set; } = true;

    [JsonProperty("farmland")]
    public bool Farmland { get; set; } = true;

    [JsonProperty("buildings")]
    public bool Buildings { get; set; } = true;

    [JsonProperty("coastline")]
    public bool Coastline { get; set; } = true;

    [JsonProperty("chunkGrid")]
    public bool ChunkGrid { get; set; } = true;
}

/// <summary>
/// Payload for <c>bpp:setViewMode</c> (WPF -> PetitMaker).
/// </summary>
public sealed class BppSetViewModePayload
{
    /// <summary>Normalized PetitMaker view mode: <c>"2d"</c> or <c>"3d"</c>.</summary>
    [JsonProperty("mode")]
    public string Mode { get; set; } = "3d";

    [JsonProperty("layers", NullValueHandling = NullValueHandling.Ignore)]
    public BppLayerVisibilityOptions? Layers { get; set; }
}

/// <summary>
/// Payload for <c>bpp:setTheme</c> (WPF -> PetitMaker).
/// </summary>
public sealed class BppSetThemePayload
{
    /// <summary><c>"light"</c> (Warm Cream) or <c>"dark"</c> (Deep Cocoa).</summary>
    [JsonProperty("theme")]
    public string Theme { get; set; } = "light";

    [JsonProperty("canvasBackground")]
    public string CanvasBackground { get; set; } = "#FAF7EC";

    [JsonProperty("surfaceBackground")]
    public string SurfaceBackground { get; set; } = "#FFFDF6";
}

/// <summary>
/// Payload for <c>bpp:resetCamera</c> (WPF -> PetitMaker).
/// </summary>
public sealed class BppResetCameraPayload
{
    [JsonProperty("animate")]
    public bool Animate { get; set; } = true;
}

/// <summary>
/// Payload for <c>bpp:requestSaveExport</c> (WPF -> PetitMaker).
/// </summary>
public sealed class BppRequestSaveExportPayload
{
    [JsonProperty("reason", NullValueHandling = NullValueHandling.Ignore)]
    public string? Reason { get; set; }
}

/// <summary>
/// Payload for <c>pm:ready</c> (PetitMaker -> WPF).
/// </summary>
public sealed class PmReadyPayload
{
    [JsonProperty("version")]
    public string Version { get; set; } = string.Empty;

    [JsonProperty("edition")]
    public string Edition { get; set; } = "lite";

    [JsonProperty("viewMode")]
    public string ViewMode { get; set; } = "2d";

    [JsonProperty("assetsBaseUrl", NullValueHandling = NullValueHandling.Ignore)]
    public string? AssetsBaseUrl { get; set; }

    [JsonProperty("capabilities", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? Capabilities { get; set; }
}

/// <summary>
/// Payload for <c>pm:saveExported</c> (PetitMaker -> WPF).
/// </summary>
public sealed class PmSaveExportedPayload
{
    [JsonProperty("saveJson")]
    public string SaveJson { get; set; } = string.Empty;

    [JsonProperty("templateId", NullValueHandling = NullValueHandling.Ignore)]
    public string? TemplateId { get; set; }

    [JsonProperty("planetName", NullValueHandling = NullValueHandling.Ignore)]
    public string? PlanetName { get; set; }

    [JsonProperty("version")]
    public int Version { get; set; } = 3;

    [JsonProperty("objectCount")]
    public int ObjectCount { get; set; }
}

/// <summary>
/// Payload for <c>pm:missingAssets</c> (PetitMaker -> WPF).
/// </summary>
public sealed class PmMissingAssetsPayload
{
    [JsonProperty("assets")]
    public List<string> Assets { get; set; } = [];

    [JsonProperty("totalMissing")]
    public int TotalMissing { get; set; }

    [JsonProperty("fallbackActive")]
    public bool FallbackActive { get; set; } = true;
}

/// <summary>
/// Payload for <c>pm:error</c> (PetitMaker -> WPF).
/// </summary>
public sealed class PmErrorPayload
{
    [JsonProperty("code")]
    public string Code { get; set; } = "unknown";

    [JsonProperty("message")]
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Serializer and parser for strongly-typed PetitMaker bridge messages.
/// </summary>
public static class PetitMakerBridgeCodec
{
    private static readonly JsonSerializerSettings SerializerSettings = new()
    {
        NullValueHandling = NullValueHandling.Ignore,
        Formatting = Formatting.None,
    };

    public static string Serialize<TPayload>(string messageType, TPayload? payload, string? requestId = null)
    {
        if (string.IsNullOrWhiteSpace(messageType))
            throw new ArgumentException("Bridge message type cannot be empty.", nameof(messageType));

        var envelope = new PetitMakerBridgeEnvelope
        {
            Type = messageType,
            RequestId = requestId,
            Timestamp = DateTime.UtcNow.ToString("O"),
            Payload = payload is null ? null : JToken.FromObject(payload),
        };

        return JsonConvert.SerializeObject(envelope, SerializerSettings);
    }

    public static bool TryParseEnvelope(string rawJson, out PetitMakerBridgeEnvelope? envelope, out string? error)
    {
        envelope = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawJson))
        {
            error = "Empty bridge message.";
            return false;
        }

        try
        {
            var parsed = JsonConvert.DeserializeObject<PetitMakerBridgeEnvelope>(rawJson);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Type))
            {
                error = "Bridge message missing required 'type' field.";
                return false;
            }

            envelope = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Malformed bridge JSON: {ex.Message}";
            return false;
        }
    }

    public static TPayload? DeserializePayload<TPayload>(PetitMakerBridgeEnvelope envelope)
        where TPayload : class
    {
        if (envelope.Payload is null || envelope.Payload.Type == JTokenType.Null)
            return null;

        return envelope.Payload.ToObject<TPayload>();
    }

    public static string NormalizeViewMode(string? rawMode)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
            return "3d";

        string lower = rawMode.Trim().ToLowerInvariant();
        if (lower.StartsWith("2d", StringComparison.Ordinal) || lower.Contains("俯视", StringComparison.Ordinal))
            return "2d";

        // Both "3d" and "2.5d" map to PetitMaker's 3D/isometric renderer.
        return "3d";
    }

    public static BppSetThemePayload CreateThemePayload(bool isDark) => isDark
        ? new BppSetThemePayload
        {
            Theme = "dark",
            CanvasBackground = "#231F1C",
            SurfaceBackground = "#2E2925",
        }
        : new BppSetThemePayload
        {
            Theme = "light",
            CanvasBackground = "#FAF7EC",
            SurfaceBackground = "#FFFDF6",
        };
}
