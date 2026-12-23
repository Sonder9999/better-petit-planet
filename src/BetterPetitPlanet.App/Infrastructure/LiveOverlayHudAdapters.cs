using System.Drawing;
using BetterPetitPlanet.App.Windows;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.AutoFishing;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception.Fishing;
using Color = System.Windows.Media.Color;

namespace BetterPetitPlanet.App.Infrastructure;

internal interface ILiveOverlayHudAdapter
{
    string ModuleId { get; }
    LiveOverlayHudState? Project(AutomationTelemetry? telemetry, Size client, string stopHint);
}

internal sealed class LiveOverlayHudAdapters(UILocalization text)
{
    // Registration order determines priority when multiple modules are running.
    private readonly ILiveOverlayHudAdapter[] _adapters =
        [new FishingHudAdapter(text), new MapScannerHudAdapter(text)];

    public ModuleStatus? SelectPrimary(Dictionary<string, ModuleStatus> active)
    {
        foreach (var adapter in _adapters)
            if (active.TryGetValue(adapter.ModuleId, out var status)) return status;
        foreach (var status in active.Values) return status;
        return null;
    }

    public LiveOverlayHudState Project(ModuleStatus status, Size client)
    {
        string hint = text.Get("UI.Overlay.StopHint");
        foreach (var adapter in _adapters)
            if (adapter.ModuleId == status.ModuleId && adapter.Project(status.Telemetry, client, hint) is { } hud)
                return hud;

        // Unknown modules and initial statuses without telemetry use the same localized fallback.
        return new(text.Get(status.LocalizationKey), text.Get($"UI.ModuleStatus.{status.Code}"), null,
            hint, Color.FromRgb(56, 189, 248), []);
    }
}

internal sealed class MapScannerHudAdapter(UILocalization text) : ILiveOverlayHudAdapter
{
    public string ModuleId => "map-scanner";

    public LiveOverlayHudState? Project(AutomationTelemetry? telemetry, Size client, string stopHint)
    {
        if (telemetry is not MapScannerTelemetry map) return null;
        // The capture pipeline publishes one-based coordinates only while acquiring tiles.
        string? progress = map is { CapturedTiles: > 0, CurrentRow: > 0, CurrentCol: > 0 }
            ? text.Get("UI.Map.TileProgress", ("count", map.CapturedTiles), ("row", map.CurrentRow), ("column", map.CurrentCol))
            : null;
        return new(text.Get("UI.Page.MapScanner"), text.Get($"UI.Map.Stage.{map.Stage}"), progress,
            stopHint, Color.FromRgb(244, 200, 93), []);
    }
}

internal sealed class FishingHudAdapter(UILocalization text) : ILiveOverlayHudAdapter
{
    private static readonly Color Emerald = Color.FromRgb(52, 211, 153);
    private static readonly Color Gold = Color.FromRgb(244, 200, 93);
    private static readonly Color Sky = Color.FromRgb(56, 189, 248);
    private static readonly Color Amber = Color.FromRgb(251, 146, 60);
    private static readonly Color Coral = Color.FromRgb(248, 113, 113);

    public string ModuleId => AutoFishingModule.Id;

    public LiveOverlayHudState? Project(AutomationTelemetry? telemetry, Size client, string stopHint)
    {
        if (telemetry is not FishingTelemetry ft) return null;
        string title = ft.PatrolMode == FishingPatrolMode.Fixed
            ? text.Get("UI.Page.AutoFishing")
            : text.Get($"UI.Fishing.Patrol.Mode.{ft.PatrolMode}");
        string primary = ft.PatrolMode != FishingPatrolMode.Fixed && ft.PatrolPhase != FishingPatrolPhase.FishingStop
            ? text.Get($"UI.Fishing.Patrol.Phase.{ft.PatrolPhase}")
            : text.Get($"UI.Fishing.Stage.{ft.Stage}");
        string? secondary = ft.PatrolMode != FishingPatrolMode.Fixed && ft.PatrolTotalStops > 0
            ? text.Get("UI.Overlay.Fishing.PatrolMeta",
                ("loop", Math.Max(1, ft.PatrolLoop)),
                ("stop", ft.PatrolStopIndex),
                ("total", ft.PatrolTotalStops),
                ("caught", ft.PatrolCaughtCount))
            : null;
        var accent = ft.Code == FishingStatusCode.PausedOutOfFood ? Amber
            : ft.Stage is FishingStage.Hooking or FishingStage.Reeling ? Emerald
            : ft.PatrolPhase is FishingPatrolPhase.Moving or FishingPatrolPhase.AligningWaterline ? Sky
            : Gold;
        return new(title, primary, secondary, stopHint, accent, ConvertFishingBoxes(ft, client));
    }

    private IReadOnlyList<LiveOverlayBox> ConvertFishingBoxes(FishingTelemetry ft, Size client)
    {
        if (ft.Boxes.IsDefaultOrEmpty || client.Width <= 0 || client.Height <= 0)
            return [];
        var list = new List<LiveOverlayBox>(ft.Boxes.Length);
        foreach (var b in ft.Boxes)
        {
            if (b.ClientBounds.Width <= 0 || b.ClientBounds.Height <= 0) continue;
            var (accent, dashed, label) = b.Kind switch
            {
                FishingOverlayKind.Shadow => (b.Shadow == ShadowType.GoldenShadow ? Gold : Sky, false,
                    b.Confidence > 0 ? $"{text.Get("UI.Overlay.Fishing.Shadow")} {b.Confidence:P0}" : text.Get("UI.Overlay.Fishing.Shadow")),
                FishingOverlayKind.AimRingSolid => (Emerald, false, text.Get("UI.Overlay.Fishing.Locked")),
                FishingOverlayKind.AimRingDashed => (Amber, true, text.Get("UI.Overlay.Fishing.Aiming")),
                FishingOverlayKind.AimRingInvalid => (Coral, true, ""),
                FishingOverlayKind.WaterHook => (Emerald, false, text.Get("UI.Overlay.Fishing.Bite")),
                FishingOverlayKind.Line => (Gold, false, ""),
                _ => (Sky, true, "")
            };
            list.Add(new LiveOverlayBox(
                b.ClientBounds.X / (double)client.Width,
                b.ClientBounds.Y / (double)client.Height,
                b.ClientBounds.Width / (double)client.Width,
                b.ClientBounds.Height / (double)client.Height,
                label, accent, dashed));
        }
        return list;
    }
}
