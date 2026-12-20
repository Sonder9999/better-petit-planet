using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.MapScanner;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MapScannerPageViewModel : ObservableObject
{
    private const string PresetAutoLabel = "自动检测";
    private const string Preset2KLabel = "2560×1440 (2K)";
    private const string Preset1080Label = "1920×1080 (1080p)";
    private const string PresetCustomLabel = "自定义";

    private readonly IMapScannerService _service;
    private bool _suppressPresetSync;

    public IReadOnlyList<string> ResolutionPresetOptions { get; } =
        [PresetAutoLabel, Preset2KLabel, Preset1080Label, PresetCustomLabel];

    [ObservableProperty] private string _selectedResolutionPreset = PresetAutoLabel;
    [ObservableProperty] private string _detectedWindowResolutionText = "未检测到窗口";
    [ObservableProperty] private int _horizontalHoldMs;
    [ObservableProperty] private int _verticalHoldMs;
    [ObservableProperty] private int _postMoveSettleMs;
    [ObservableProperty] private int _targetZoomClicks;
    [ObservableProperty] private bool _enableChunkGridRectification;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _stageText = "已就绪";
    [ObservableProperty] private string _progressDetailText = "等待启动扫描或离线重拼";
    [ObservableProperty] private string _tileStatsText = "0 张";
    [ObservableProperty] private string _rowColText = "未开始采集";
    [ObservableProperty] private string _registrationStatsText = "--";
    [ObservableProperty] private string _chunkGridText = "16×16 网格待检测";
    [ObservableProperty] private string _elapsedText = "0.0 s";

    [ObservableProperty] private string _selectedPreviewKind = "square";
    [ObservableProperty] private BitmapImage? _previewImage;
    [ObservableProperty] private string _previewCaption = "启动扫描或离线重拼后显示图像";
    [ObservableProperty] private IReadOnlyList<string> _recentLogs = [];

    [ObservableProperty] private string? _stitchedImagePath;
    [ObservableProperty] private string? _squareStitchedPath;

    public bool CanStart => !IsRunning;
    public bool CanStop => IsRunning;
    public bool HasPreviewImage => PreviewImage is not null;
    public bool HasStitchedOutput => !string.IsNullOrEmpty(StitchedImagePath) && File.Exists(StitchedImagePath);
    public bool HasSquareOutput => !string.IsNullOrEmpty(SquareStitchedPath) && File.Exists(SquareStitchedPath);

    public MapScannerPageViewModel(IMapScannerService service)
    {
        _service = service;
        _suppressPresetSync = true;
        _selectedResolutionPreset = MapPresetKeyToLabel(service.ResolutionPreset);
        _horizontalHoldMs = service.HorizontalHoldMs;
        _verticalHoldMs = service.VerticalHoldMs;
        _postMoveSettleMs = service.PostMoveSettleMs;
        _targetZoomClicks = service.TargetZoomClicks;
        _enableChunkGridRectification = service.EnableChunkGridRectification;
        _suppressPresetSync = false;

        RefreshDetectedWindowResolution();
        _service.StateChanged += OnServiceStateChanged;
        ApplySnapshot(_service.CurrentSnapshot);
    }

    public void RefreshDetectedWindowResolution()
    {
        var (w, h, suggested) = _service.DetectGameWindowResolution();
        if (w > 0 && h > 0)
        {
            DetectedWindowResolutionText = $"{w}×{h} ({suggested})";
            if (!IsRunning && _service.ResolutionPreset == "Auto")
            {
                int targetH = suggested == "1080p" ? 160 : 55;
                int targetV = suggested == "1080p" ? 140 : 50;
                int targetSettle = suggested == "1080p" ? 420 : 400;
                if (HorizontalHoldMs != targetH || VerticalHoldMs != targetV || PostMoveSettleMs != targetSettle)
                {
                    _suppressPresetSync = true;
                    HorizontalHoldMs = targetH;
                    VerticalHoldMs = targetV;
                    PostMoveSettleMs = targetSettle;
                    _service.HorizontalHoldMs = targetH;
                    _service.VerticalHoldMs = targetV;
                    _service.PostMoveSettleMs = targetSettle;
                    _suppressPresetSync = false;
                }
            }
        }
        else
        {
            DetectedWindowResolutionText = "未检测到窗口";
        }
    }

    partial void OnSelectedResolutionPresetChanged(string value)
    {
        if (_suppressPresetSync) return;
        string key = MapPresetLabelToKey(value);
        _service.ResolutionPreset = key;
        _suppressPresetSync = true;
        HorizontalHoldMs = _service.HorizontalHoldMs;
        VerticalHoldMs = _service.VerticalHoldMs;
        PostMoveSettleMs = _service.PostMoveSettleMs;
        _suppressPresetSync = false;
    }

    partial void OnHorizontalHoldMsChanged(int value)
    {
        _service.HorizontalHoldMs = value;
        MarkCustomPresetIfManual();
    }

    partial void OnVerticalHoldMsChanged(int value)
    {
        _service.VerticalHoldMs = value;
        MarkCustomPresetIfManual();
    }

    partial void OnPostMoveSettleMsChanged(int value)
    {
        _service.PostMoveSettleMs = value;
        MarkCustomPresetIfManual();
    }

    partial void OnTargetZoomClicksChanged(int value) => _service.TargetZoomClicks = value;
    partial void OnEnableChunkGridRectificationChanged(bool value) => _service.EnableChunkGridRectification = value;

    private void MarkCustomPresetIfManual()
    {
        if (_suppressPresetSync || SelectedResolutionPreset == PresetCustomLabel) return;
        _suppressPresetSync = true;
        SelectedResolutionPreset = PresetCustomLabel;
        _service.ResolutionPreset = "Custom";
        _suppressPresetSync = false;
    }

    private static string MapPresetKeyToLabel(string key) => key switch
    {
        "2K" => Preset2KLabel,
        "1080p" => Preset1080Label,
        "Custom" => PresetCustomLabel,
        _ => PresetAutoLabel
    };

    private static string MapPresetLabelToKey(string label) => label switch
    {
        Preset2KLabel => "2K",
        Preset1080Label => "1080p",
        PresetCustomLabel => "Custom",
        _ => "Auto"
    };

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
    }

    partial void OnPreviewImageChanged(BitmapImage? value) => OnPropertyChanged(nameof(HasPreviewImage));
    partial void OnStitchedImagePathChanged(string? value) => OnPropertyChanged(nameof(HasStitchedOutput));
    partial void OnSquareStitchedPathChanged(string? value) => OnPropertyChanged(nameof(HasSquareOutput));

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        var snapshot = _service.CurrentSnapshot;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            ApplySnapshot(snapshot);
        else
            dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(MapScannerSnapshot snap)
    {
        IsRunning = snap.IsRunning;
        StatusMessage = string.IsNullOrWhiteSpace(snap.StatusMessage) ? _service.StatusText : snap.StatusMessage;
        ProgressPercent = Math.Clamp(snap.ProgressPercent, 0, 100);

        StageText = snap.Stage switch
        {
            MapScannerStage.PreparingMap => "准备地图",
            MapScannerStage.SeekingCorner => "归位锚点",
            MapScannerStage.CapturingTiles => "S 型采集",
            MapScannerStage.Stitching => "全局拼接",
            MapScannerStage.RectifyingGrid => "网格矫正",
            MapScannerStage.Exporting => "写出图像",
            MapScannerStage.Completed => "已完成",
            MapScannerStage.Cancelled => "已取消",
            MapScannerStage.Failed => "运行异常",
            _ => "已就绪"
        };

        ProgressDetailText = snap.IsRunning
            ? $"进度 {ProgressPercent:F0}%"
            : snap.Stage == MapScannerStage.Failed
                ? (string.IsNullOrWhiteSpace(StatusMessage) ? "运行异常" : StatusMessage)
                : snap.Stage == MapScannerStage.Completed
                    ? "图像拼接完成"
                    : "等待启动任务";

        TileStatsText = snap.StitchedTiles > 0
            ? $"{snap.StitchedTiles} / {snap.CapturedTiles} 张"
            : $"{snap.CapturedTiles} 张";

        RowColText = snap.CurrentRow > 0
            ? $"第 {snap.CurrentRow} 行 · 第 {snap.CurrentCol} 列"
            : snap.StitchedTiles > 0 ? "已完成全局配准" : "左下角锚定 · S 型采集";

        RegistrationStatsText = snap.MedianResidualPx > 0
            ? $"残差 {snap.MedianResidualPx:F2} px"
            : snap.IsRunning ? "计算中..." : "--";

        ChunkGridText = string.IsNullOrWhiteSpace(snap.ChunkGridSummary) ? "16×16 网格待检测" : snap.ChunkGridSummary;
        ElapsedText = $"{snap.ElapsedSeconds:F1} s";
        RecentLogs = snap.RecentLogs.Count > 0
            ? snap.RecentLogs.Take(12).ToArray()
            : ["日志将同步写入 data/logs/better_petit_planet.log"];

        StitchedImagePath = snap.StitchedImagePath;
        SquareStitchedPath = snap.SquareStitchedPath;

        if (snap.IsRunning && snap.LivePreviewPng is { Length: > 0 })
        {
            PreviewImage = DecodeBitmapFromBytes(snap.LivePreviewPng);
            PreviewCaption = snap.Stage == MapScannerStage.CapturingTiles
                ? $"实时采集 · 第 {snap.CurrentRow} 行 第 {snap.CurrentCol} 列"
                : $"处理中 · {StageText}";
        }
        else if (!snap.IsRunning)
        {
            RefreshSelectedOutputPreview();
        }
    }

    private void RefreshSelectedOutputPreview()
    {
        string? targetPath = SelectedPreviewKind switch
        {
            "square" when HasSquareOutput => SquareStitchedPath,
            "stitched" when HasStitchedOutput => StitchedImagePath,
            _ when HasSquareOutput => SquareStitchedPath,
            _ when HasStitchedOutput => StitchedImagePath,
            _ => null
        };

        if (targetPath is not null)
        {
            PreviewImage = DecodeBitmapFromFile(targetPath);
            PreviewCaption = SelectedPreviewKind == "stitched" && targetPath == StitchedImagePath
                ? $"拼接原图 ({Path.GetFileName(targetPath)})"
                : $"16×16 正方形矫正图 ({Path.GetFileName(targetPath)})";
        }
    }

    private static BitmapImage? DecodeBitmapFromBytes(byte[] pngBytes)
    {
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(pngBytes);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private static BitmapImage? DecodeBitmapFromFile(string filePath)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 1080;
            bmp.UriSource = new Uri(filePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    [RelayCommand]
    private async Task StartScanAsync()
    {
        StatusMessage = await _service.StartAsync();
        ApplySnapshot(_service.CurrentSnapshot);
    }

    [RelayCommand]
    private async Task StopScanAsync()
    {
        StatusMessage = await _service.StopAsync();
        ApplySnapshot(_service.CurrentSnapshot);
    }

    [RelayCommand]
    private async Task StitchOfflineDirectoryAsync()
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择包含 tile_XXX_rYY_cZZ.png 瓦片的离线采集目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            InitialDirectory = Directory.Exists(_service.CapturesDirectoryPath)
                ? _service.CapturesDirectoryPath
                : AppPathResolver.InstallRoot
        };

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        StatusMessage = await _service.StitchDirectoryAsync(dialog.SelectedPath);
        ApplySnapshot(_service.CurrentSnapshot);
    }

    [RelayCommand]
    private void SelectPreview(string kind)
    {
        SelectedPreviewKind = kind;
        RefreshSelectedOutputPreview();
    }

    [RelayCommand]
    private void OpenOutputDirectory()
    {
        OpenShellPath(_service.OutputDirectoryPath, createIfDir: true);
    }

    [RelayCommand]
    private void OpenStitchedImage()
    {
        if (SelectedPreviewKind == "stitched" && HasStitchedOutput)
            OpenShellPath(StitchedImagePath!, createIfDir: false);
        else if (HasSquareOutput)
            OpenShellPath(SquareStitchedPath!, createIfDir: false);
        else if (HasStitchedOutput)
            OpenShellPath(StitchedImagePath!, createIfDir: false);
    }

    private void OpenShellPath(string path, bool createIfDir)
    {
        try
        {
            if (createIfDir) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开路径失败: {ex.Message}";
        }
    }
}
