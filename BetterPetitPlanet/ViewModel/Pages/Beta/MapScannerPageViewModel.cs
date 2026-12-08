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

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MapScannerPageViewModel : ObservableObject
{
    private const string PresetAutoLabel = "自动检测 (按游戏窗口)";
    private const string Preset2KLabel = "2560×1440 (2K · 已验证)";
    private const string Preset1080Label = "1920×1080 (1080p · 未验证)";
    private const string PresetCustomLabel = "自定义";

    private readonly IMapScannerService _service;
    private bool _suppressPresetSync;

    public IReadOnlyList<string> ResolutionPresetOptions { get; } =
        [PresetAutoLabel, Preset2KLabel, Preset1080Label, PresetCustomLabel];

    [ObservableProperty] private string _selectedResolutionPreset = PresetAutoLabel;
    [ObservableProperty] private string _detectedWindowResolutionText = "未检测到游戏窗口";
    [ObservableProperty] private int _horizontalHoldMs;
    [ObservableProperty] private int _verticalHoldMs;
    [ObservableProperty] private int _postMoveSettleMs;
    [ObservableProperty] private int _targetZoomClicks;
    [ObservableProperty] private bool _enableChunkGridRectification;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _stageText = "已就绪";
    [ObservableProperty] private string _progressDetailText = "等待启动全岛扫描或离线重拼";
    [ObservableProperty] private string _tileStatsText = "0 张";
    [ObservableProperty] private string _rowColText = "未开始采集";
    [ObservableProperty] private string _registrationStatsText = "--";
    [ObservableProperty] private string _chunkGridText = "16×16 区块网格待检测";
    [ObservableProperty] private string _outputSummaryText = "暂无产物";
    [ObservableProperty] private string _elapsedText = "0.0 s";

    [ObservableProperty] private string _selectedPreviewKind = "square";
    [ObservableProperty] private BitmapImage? _previewImage;
    [ObservableProperty] private string _previewCaption = "启动实时扫描或离线重拼后，此处显示当前采集画面与拼接产物";
    [ObservableProperty] private IReadOnlyList<string> _recentLogs = [];

    [ObservableProperty] private string? _stitchedImagePath;
    [ObservableProperty] private string? _squareStitchedPath;
    [ObservableProperty] private string? _terrainPreviewPath;
    [ObservableProperty] private string? _gridComparisonPath;
    [ObservableProperty] private string? _petitMakerSavePath;

    public string RunningBadgeText => IsRunning ? StageText : "已就绪";
    public bool CanStart => !IsRunning;
    public bool CanStop => IsRunning;
    public bool IsDevTerrainExportEnabled => _service.IsDevTerrainExportEnabled;
    public string ChunkGridOptionTitle => IsDevTerrainExportEnabled ? "16×16 区块网格矫正与导出" : "16×16 区块正方形矫正";
    public string ChunkGridOptionDescription => IsDevTerrainExportEnabled
        ? "生成正方形矫正图与 PetitMaker v3 存档"
        : "按 16×16 区域负荷网格将拼接图矫正为标准正方形";
    public bool HasPreviewImage => PreviewImage is not null;
    public bool HasStitchedOutput => !string.IsNullOrEmpty(StitchedImagePath) && File.Exists(StitchedImagePath);
    public bool HasSquareOutput => !string.IsNullOrEmpty(SquareStitchedPath) && File.Exists(SquareStitchedPath);
    public bool HasTerrainOutput => IsDevTerrainExportEnabled && !string.IsNullOrEmpty(TerrainPreviewPath) && File.Exists(TerrainPreviewPath);
    public bool HasComparisonOutput => IsDevTerrainExportEnabled && !string.IsNullOrEmpty(GridComparisonPath) && File.Exists(GridComparisonPath);
    public bool HasPetitMakerOutput => IsDevTerrainExportEnabled && !string.IsNullOrEmpty(PetitMakerSavePath) && File.Exists(PetitMakerSavePath);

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
            string tag = suggested == "2K" ? "2K 已验证" : "1080p 未验证";
            DetectedWindowResolutionText = $"当前窗口：{w} × {h}（匹配 {tag}）";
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
            DetectedWindowResolutionText = "当前窗口：未检测到《星布谷地》";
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
        OnPropertyChanged(nameof(RunningBadgeText));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
    }

    partial void OnStageTextChanged(string value) => OnPropertyChanged(nameof(RunningBadgeText));
    partial void OnPreviewImageChanged(BitmapImage? value) => OnPropertyChanged(nameof(HasPreviewImage));

    partial void OnStitchedImagePathChanged(string? value) => OnPropertyChanged(nameof(HasStitchedOutput));
    partial void OnSquareStitchedPathChanged(string? value) => OnPropertyChanged(nameof(HasSquareOutput));
    partial void OnTerrainPreviewPathChanged(string? value) => OnPropertyChanged(nameof(HasTerrainOutput));
    partial void OnGridComparisonPathChanged(string? value) => OnPropertyChanged(nameof(HasComparisonOutput));
    partial void OnPetitMakerSavePathChanged(string? value) => OnPropertyChanged(nameof(HasPetitMakerOutput));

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
            MapScannerStage.ModelingTerrain => "2.5D 建模",
            MapScannerStage.Exporting => "写出产物",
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
                    ? "全部阶段已完成"
                    : "等待启动任务";

        TileStatsText = snap.StitchedTiles > 0
            ? $"{snap.StitchedTiles} / {snap.CapturedTiles} 张"
            : $"{snap.CapturedTiles} 张";

        RowColText = snap.CurrentRow > 0
            ? $"当前第 {snap.CurrentRow} 行 · 第 {snap.CurrentCol} 列"
            : snap.StitchedTiles > 0 ? "已完成全局配准" : "左下角锚定 · S 型路径";

        RegistrationStatsText = snap.MedianResidualPx > 0
            ? $"残差 {snap.MedianResidualPx:F2} px"
            : snap.IsRunning ? "计算中..." : "--";

        ChunkGridText = string.IsNullOrWhiteSpace(snap.ChunkGridSummary) ? "16×16 区块网格待检测" : snap.ChunkGridSummary;

        OutputSummaryText = snap.CanvasWidth > 0 && snap.CanvasHeight > 0
            ? $"{snap.CanvasWidth} × {snap.CanvasHeight} px"
            : HasStitchedOutput ? "已有历史输出" : "暂无产物";

        ElapsedText = $"{snap.ElapsedSeconds:F1} s";
        RecentLogs = snap.RecentLogs.Count > 0
            ? snap.RecentLogs.Take(12).ToArray()
            : ["日志将同步写入 data/logs/better_petit_planet.log"];

        StitchedImagePath = snap.StitchedImagePath;
        SquareStitchedPath = snap.SquareStitchedPath;
        TerrainPreviewPath = snap.TerrainPreviewPath;
        GridComparisonPath = snap.GridComparisonPath;
        PetitMakerSavePath = snap.PetitMakerSavePath;

        if (snap.IsRunning && snap.LivePreviewPng is { Length: > 0 })
        {
            PreviewImage = DecodeBitmapFromBytes(snap.LivePreviewPng);
            PreviewCaption = snap.Stage == MapScannerStage.CapturingTiles
                ? $"实时采集画面 · 第 {snap.CurrentRow} 行 第 {snap.CurrentCol} 列（已采集 {snap.CapturedTiles} 张）"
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
            "terrain" when HasTerrainOutput => TerrainPreviewPath,
            "comparison" when HasComparisonOutput => GridComparisonPath,
            _ when HasSquareOutput => SquareStitchedPath,
            _ when HasStitchedOutput => StitchedImagePath,
            _ when HasTerrainOutput => TerrainPreviewPath,
            _ => null
        };

        if (targetPath is not null)
        {
            PreviewImage = DecodeBitmapFromFile(targetPath);
            PreviewCaption = SelectedPreviewKind switch
            {
                "square" when HasSquareOutput => $"16×16 正方形区块矫正全图 ({Path.GetFileName(targetPath)})",
                "terrain" => $"2.5D 高程与地形分类预览 ({Path.GetFileName(targetPath)})",
                "comparison" => $"16×16 正方形区块矫正对比图 ({Path.GetFileName(targetPath)})",
                _ => $"全岛无缝拼接结果 ({Path.GetFileName(targetPath)})"
            };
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
                : AppContext.BaseDirectory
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
        if (HasSquareOutput) OpenShellPath(SquareStitchedPath!, createIfDir: false);
        else if (HasStitchedOutput) OpenShellPath(StitchedImagePath!, createIfDir: false);
    }

    [RelayCommand]
    private void OpenPetitMakerSave()
    {
        if (HasPetitMakerOutput) OpenShellPath(PetitMakerSavePath!, createIfDir: false);
    }

    [RelayCommand]
    private void OpenPetitMakerWeb()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://petitmaker.com.cn/") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ProgressDetailText = $"打开谷地工坊失败: {ex.Message}";
        }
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
