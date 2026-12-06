using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace BetterPetitPlanet.Core.Beta;

/// <summary>
/// Metadata describing a Beta experimental module and its backend connection state.
/// </summary>
public sealed record BetaModuleDescriptor(
    string ModuleId,
    string DisplayName,
    string Category,
    string BadgeText,
    string SourceProjectHint,
    bool IsBackendConnected);

/// <summary>
/// Normalized (0..1) detection/ROI bounding box rendered in the live vision preview panel.
/// </summary>
public sealed record VisionOverlayBox(
    string Id,
    string Label,
    double LeftPercent,
    double TopPercent,
    double WidthPercent,
    double HeightPercent,
    string ColorHex,
    bool IsDashed = false);

/// <summary>
/// Snapshot of the right-hand real-time visual recognition preview surface.
/// </summary>
public sealed record VisionPreviewSnapshot(
    string PanelTitle,
    string StatusStripText,
    string FooterNote,
    IReadOnlyList<VisionOverlayBox> Boxes,
    ImageSource? PreviewImage = null);

/// <summary>
/// Common lifecycle contract for all Beta experimental modules.
/// Future standalone projects (petit_music_game, map_scanner, petit_fishing, petit_tree_flower, lab)
/// implement their specific sub-interface and replace the DI stub registration in App.xaml.cs.
/// </summary>
public interface IBetaModuleService
{
    BetaModuleDescriptor Descriptor { get; }
    bool IsRunning { get; }
    string StatusText { get; }

    event EventHandler? StateChanged;

    Task<string> StartAsync(CancellationToken cancellationToken = default);
    Task<string> StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Shared contract for Beta modules that render live WGC frame capture + ROI/detection overlays.
/// </summary>
public interface IVisionPreviewProvider
{
    bool ShowRoiOverlay { get; set; }
    VisionPreviewSnapshot GetPreviewSnapshot();
    Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default);
}
