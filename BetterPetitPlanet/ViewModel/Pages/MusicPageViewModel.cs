using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.GameTask.Music.Rendering;
using BetterPetitPlanet.GameTask.Music.Service;
using BetterPetitPlanet.GameTask.Music.Skins;
using BetterPetitPlanet.View.Controls.Music;
using BetterPetitPlanet.View.Windows;
using Serilog;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.ViewModel.Pages;

public sealed class SongItemViewModel : ObservableObject
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Instrument { get; set; } = string.Empty;
    public string Format { get; set; } = ScoreSourceFormats.PetitJson;
    public string Duration { get; set; } = "00:00";
    public double Bpm { get; set; } = 120.0;
    public string FilePath { get; set; } = string.Empty;
    public PerformanceTimeline Timeline { get; set; } = null!;
}

public partial class MusicPageViewModel : ObservableObject
{
    private const string FluteStudioUrl = "https://petit-flute.hodaru.com/";

    private readonly IConfigService _configService;
    private readonly MusicLibraryService _libraryService;
    private readonly MusicPlaybackService _playbackService;
    private readonly GameProcessDetector? _processDetector;
    private readonly InstrumentDetector? _instrumentDetector;
    private readonly GameTaskManager? _taskManager;
    private readonly MusicSessionCoordinator? _coordinator;
    private readonly MusicSkinRepository? _skinRepository;
    private readonly MusicOverlayPresenter? _overlayPresenter;
    private readonly MainWindowViewModel? _shell;
    private readonly DispatcherTimer? _instrumentCheckTimer;

    [ObservableProperty]
    private string _songsDirectory = string.Empty;

    [ObservableProperty]
    private string _selectedInstrument = "全部乐器";

    [ObservableProperty]
    private string _selectedFormat = "全部格式";

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private string _currentSongTitle = "等待播放";

    [ObservableProperty]
    private string _currentSongArtist = "未选择乐曲";

    [ObservableProperty]
    private string _currentSongSubtitle = "等待选择曲谱 · --";

    [ObservableProperty]
    private double _currentPosition;

    [ObservableProperty]
    private double _totalDuration = 100.0;

    [ObservableProperty]
    private int _currentNoteIndex;

    [ObservableProperty]
    private int _totalNotes = 1;

    public int MaximumNoteIndex => Math.Max(0, TotalNotes - 1);

    partial void OnTotalNotesChanged(int value) => OnPropertyChanged(nameof(MaximumNoteIndex));

    [ObservableProperty]
    private string _currentTimeText = "00:00";

    [ObservableProperty]
    private string _totalTimeText = "00:00";

    [ObservableProperty]
    private bool _isMouseInput;

    public bool AutoFocusGameOnPlayback
    {
        get => _configService.Config.Music.AutoFocusGameOnPlayback;
        set
        {
            _configService.Config.Music.AutoFocusGameOnPlayback = value;
            _configService.Save();
            OnPropertyChanged();
        }
    }

    public bool MidiMelodyOnlyMode
    {
        get => _configService.Config.Music.MidiImport.MelodyOnlyMode;
        set
        {
            if (_configService.Config.Music.MidiImport.MelodyOnlyMode != value)
            {
                _configService.Config.Music.MidiImport.MelodyOnlyMode = value;
                _configService.Save();
                OnPropertyChanged();
                _ = RefreshSongsAsync();
            }
        }
    }

    [ObservableProperty]
    private SongItemViewModel? _selectedSong;

    [ObservableProperty]
    private SymbolRegular _playPauseSymbol = SymbolRegular.Play24;

    [ObservableProperty]
    private MusicPlaybackMode _playbackMode = MusicPlaybackMode.PlayOnce;

    [ObservableProperty]
    private SymbolRegular _playbackModeSymbol = SymbolRegular.ArrowRight24;

    [ObservableProperty]
    private string _playbackModeToolTip = "播放模式：单曲播放 (弹完停止)";

    public string SongCountText => $"{Songs.Count} / {_allSongs.Count}";

    [ObservableProperty] private string _currentSkinTitle = "静思浮梦";
    [ObservableProperty] private string _currentSkinSubtitle = "点击右侧配置主题与光效";
    [ObservableProperty] private ImageSource? _currentSkinThumbnail;
    [ObservableProperty] private string _overlayStatusText = "WPF 轻量渲染";

    public bool OverlayEnabled
    {
        get => _configService.Config.MusicOverlay.Enabled;
        set
        {
            if (_configService.Config.MusicOverlay.Enabled != value)
            {
                _configService.Config.MusicOverlay.Enabled = value;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public bool UseGpuOverlay
    {
        get => _configService.Config.MusicOverlay.Backend == MusicOverlayBackend.Gpu;
        set
        {
            var next = value ? MusicOverlayBackend.Gpu : MusicOverlayBackend.Wpf;
            if (_configService.Config.MusicOverlay.Backend != next)
            {
                _configService.Config.MusicOverlay.Backend = next;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public int FallDurationMs
    {
        get => _configService.Config.MusicOverlay.FallDurationMs;
        set
        {
            int clamped = Math.Clamp(value, 500, 10000);
            if (_configService.Config.MusicOverlay.FallDurationMs != clamped)
            {
                _configService.Config.MusicOverlay.FallDurationMs = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public int VisualOffsetMs
    {
        get => _configService.Config.MusicOverlay.VisualOffsetMs;
        set
        {
            int clamped = Math.Clamp(value, -2000, 2000);
            if (_configService.Config.MusicOverlay.VisualOffsetMs != clamped)
            {
                _configService.Config.MusicOverlay.VisualOffsetMs = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public double LayoutScale
    {
        get => _configService.Config.MusicOverlay.Layout.Scale;
        set
        {
            double clamped = Math.Clamp(value, 0.5, 2.0);
            if (Math.Abs(_configService.Config.MusicOverlay.Layout.Scale - clamped) > 0.0001)
            {
                _configService.Config.MusicOverlay.Layout.Scale = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public double LayoutX
    {
        get => _configService.Config.MusicOverlay.Layout.X;
        set
        {
            var layout = _configService.Config.MusicOverlay.Layout;
            double clamped = Math.Clamp(value, 0.0, Math.Max(0.0, 1.0 - layout.Width));
            if (Math.Abs(layout.X - clamped) > 0.0001)
            {
                layout.X = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public double LayoutY
    {
        get => _configService.Config.MusicOverlay.Layout.Y;
        set
        {
            var layout = _configService.Config.MusicOverlay.Layout;
            double clamped = Math.Clamp(value, 0.0, Math.Max(0.0, 1.0 - layout.Height));
            if (Math.Abs(layout.Y - clamped) > 0.0001)
            {
                layout.Y = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public double LayoutWidth
    {
        get => _configService.Config.MusicOverlay.Layout.Width;
        set
        {
            var layout = _configService.Config.MusicOverlay.Layout;
            double clamped = Math.Clamp(value, 0.1, 1.0 - layout.X);
            if (Math.Abs(layout.Width - clamped) > 0.0001)
            {
                layout.Width = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public double LayoutHeight
    {
        get => _configService.Config.MusicOverlay.Layout.Height;
        set
        {
            var layout = _configService.Config.MusicOverlay.Layout;
            double clamped = Math.Clamp(value, 0.1, 1.0 - layout.Y);
            if (Math.Abs(layout.Height - clamped) > 0.0001)
            {
                layout.Height = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public double JudgementLine
    {
        get => _configService.Config.MusicOverlay.Layout.JudgementLine;
        set
        {
            var layout = _configService.Config.MusicOverlay.Layout;
            double clamped = Math.Clamp(value, 0.15, 0.98);
            if (Math.Abs(layout.JudgementLine - clamped) > 0.0001)
            {
                layout.JudgementLine = clamped;
                _configService.Save();
                OnPropertyChanged();
                ApplyOverlayConfig();
            }
        }
    }

    public bool MidiAutoTransposeToC
    {
        get => _configService.Config.Music.MidiImport.AutoTransposeToC;
        set
        {
            if (_configService.Config.Music.MidiImport.AutoTransposeToC != value)
            {
                _configService.Config.Music.MidiImport.AutoTransposeToC = value;
                _configService.Save();
                OnPropertyChanged();
                _ = RefreshSongsAsync();
            }
        }
    }

    public bool MidiSnapBlackKeysToWhite
    {
        get => _configService.Config.Music.MidiImport.SnapBlackKeysToWhite;
        set
        {
            if (_configService.Config.Music.MidiImport.SnapBlackKeysToWhite != value)
            {
                _configService.Config.Music.MidiImport.SnapBlackKeysToWhite = value;
                _configService.Save();
                OnPropertyChanged();
                _ = RefreshSongsAsync();
            }
        }
    }

    public bool MidiIgnorePercussionChannel
    {
        get => _configService.Config.Music.MidiImport.IgnorePercussionChannel;
        set
        {
            if (_configService.Config.Music.MidiImport.IgnorePercussionChannel != value)
            {
                _configService.Config.Music.MidiImport.IgnorePercussionChannel = value;
                _configService.Save();
                OnPropertyChanged();
                _ = RefreshSongsAsync();
            }
        }
    }

    public bool MidiEnableHoldNotes
    {
        get => _configService.Config.Music.MidiImport.EnableHoldNotes;
        set
        {
            if (_configService.Config.Music.MidiImport.EnableHoldNotes != value)
            {
                _configService.Config.Music.MidiImport.EnableHoldNotes = value;
                _configService.Save();
                OnPropertyChanged();
                _ = RefreshSongsAsync();
            }
        }
    }

    public string MusicFolderDisplayText => string.IsNullOrWhiteSpace(SongsDirectory) ? "尚未选择目录" : SongsDirectory;
    public string EmptyLibraryHintText => string.IsNullOrWhiteSpace(SongsDirectory) || !Directory.Exists(SongsDirectory)
        ? "尚未选择有效的曲谱目录，点击右上角“选择目录”导入乐谱"
        : "当前目录下未找到可识别的曲谱（支持 Petit JSON / MIDI .mid），或已被当前筛选条件隐藏";
    public string InputModeDisplayText => IsMouseInput ? "鼠标" : "键盘";

    public ObservableCollection<SongSectionMarker> SectionMarkers { get; } = [];

    [ObservableProperty]
    private SongSectionMarker? _currentSection;

    public bool HasSections => SectionMarkers.Count > 0;

    public ObservableCollection<SongItemViewModel> Songs { get; } = [];
    private readonly ObservableCollection<SongItemViewModel> _allSongs = [];
    private int _refreshVersion;

    public ObservableCollection<string> AvailableInstruments { get; } = new(
        new[] { "全部乐器" }.Concat(
            BetterPetitPlanet.GameTask.Music.Instrument.InstrumentRegistry.Default
                .GetAllProfiles()
                .Select(p => p.DisplayName)));
    public ObservableCollection<string> AvailableFormats { get; } = ["全部格式", ScoreSourceFormats.PetitJson, ScoreSourceFormats.Midi];

    [ObservableProperty]
    private string _instrumentStatusText = "检测中...";

    [ObservableProperty]
    private string _instrumentStatusColor = "#888888";

    public MusicPageViewModel(
        IConfigService configService,
        MusicLibraryService libraryService,
        MusicPlaybackService playbackService,
        GameProcessDetector? processDetector = null,
        InstrumentDetector? instrumentDetector = null,
        GameTaskManager? taskManager = null,
        MusicSessionCoordinator? coordinator = null,
        MusicSkinRepository? skinRepository = null,
        MusicOverlayPresenter? overlayPresenter = null,
        MainWindowViewModel? shell = null)
    {
        _configService = configService;
        _libraryService = libraryService;
        _playbackService = playbackService;
        _processDetector = processDetector;
        _instrumentDetector = instrumentDetector;
        _taskManager = taskManager;
        _coordinator = coordinator;
        _skinRepository = skinRepository;
        _overlayPresenter = overlayPresenter;
        _shell = shell;

        _songsDirectory = _configService.Config.Music.SongsDirectory;
        bool configDirty = false;

        _selectedInstrument = NormalizeInstrumentSelection(_configService.Config.Music.SelectedInstrument);
        if (!string.Equals(_configService.Config.Music.SelectedInstrument, _selectedInstrument, StringComparison.Ordinal))
        {
            _configService.Config.Music.SelectedInstrument = _selectedInstrument;
            configDirty = true;
        }

        _selectedFormat = NormalizeFormatSelection(_configService.Config.Music.SelectedFormat);
        if (!string.Equals(_configService.Config.Music.SelectedFormat, _selectedFormat, StringComparison.Ordinal))
        {
            _configService.Config.Music.SelectedFormat = _selectedFormat;
            configDirty = true;
        }

        if (configDirty)
        {
            _configService.Save();
        }
        _isMouseInput = _configService.Config.Music.InputMode == MusicInputMode.Mouse;
        _playbackMode = _configService.Config.Music.PlaybackMode;
        UpdatePlaybackModeDisplay(_playbackMode);

        var foundDir = MusicLibraryService.FindSongsDirectory(_songsDirectory);
        if (!string.IsNullOrEmpty(foundDir))
        {
            _songsDirectory = foundDir;
            if (_configService.Config.Music.SongsDirectory != foundDir)
            {
                _configService.Config.Music.SongsDirectory = foundDir;
                _configService.Save();
            }
        }

        _playbackService.StateChanged += OnPlaybackStateChanged;
        _playbackService.NotePositionChanged += OnNotePositionChanged;
        _playbackService.PlaybackCompleted += OnPlaybackCompleted;
        _playbackService.NextTrackRequested += () => Application.Current?.Dispatcher.InvokeAsync(NextTrack);
        _playbackService.PreviousTrackRequested += () => Application.Current?.Dispatcher.InvokeAsync(PreviousTrack);

        if (_instrumentDetector != null)
        {
            _instrumentDetector.DetectionUpdated += OnInstrumentDetectionUpdated;
        }

        if (_coordinator != null)
        {
            _coordinator.Changed += () =>
            {
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    InstrumentStatusText = _coordinator.Status;
                    InstrumentStatusColor = _coordinator.Ready ? "#107C41" : "#D83B01";
                });
            };
        }

        if (_processDetector != null && _instrumentDetector != null)
        {
            _instrumentCheckTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2.5)
            };
            _instrumentCheckTimer.Tick += (s, e) => CheckInstrumentStatus();
            _instrumentCheckTimer.Start();
            CheckInstrumentStatus();
        }

        if (_overlayPresenter != null)
        {
            _overlayPresenter.Changed += () => Application.Current?.Dispatcher.InvokeAsync(UpdateOverlayStatusText);
        }

        RefreshOverlaySummary();
        _ = RefreshSongsAsync();
    }

    public void RefreshOverlaySummary()
    {
        UpdateOverlayStatusText();
        OnPropertyChanged(nameof(OverlayEnabled));
        OnPropertyChanged(nameof(UseGpuOverlay));
        OnPropertyChanged(nameof(FallDurationMs));
        OnPropertyChanged(nameof(VisualOffsetMs));
        OnPropertyChanged(nameof(LayoutScale));
        OnPropertyChanged(nameof(LayoutX));
        OnPropertyChanged(nameof(LayoutY));
        OnPropertyChanged(nameof(LayoutWidth));
        OnPropertyChanged(nameof(LayoutHeight));
        OnPropertyChanged(nameof(JudgementLine));

        string skinId = _configService.Config.MusicOverlay.SkinId;
        var infos = _skinRepository?.GetAvailableSkins();
        var match = infos?.FirstOrDefault(s => InstrumentSkinPageViewModel.IsSkinIdMatch(s.Id, skinId))
                    ?? infos?.FirstOrDefault();

        if (match != null)
        {
            CurrentSkinTitle = string.IsNullOrWhiteSpace(match.DisplayName) ? match.Id : match.DisplayName;
            CurrentSkinSubtitle = string.IsNullOrWhiteSpace(match.Description) ? "七轨谱面主题皮肤" : match.Description;
            CurrentSkinThumbnail = match.IconSource ?? InstrumentPlayfieldVisuals.CreateStylizedThumbnail(match);
        }
        else
        {
            CurrentSkinTitle = "静思浮梦";
            CurrentSkinSubtitle = "点击右侧配置主题与光效";
            CurrentSkinThumbnail = MusicSkinRepository.CreateDefaultSkinCover();
        }
    }

    private void UpdateOverlayStatusText()
    {
        if (!string.IsNullOrWhiteSpace(_overlayPresenter?.RenderError))
        {
            OverlayStatusText = _overlayPresenter.RenderError;
            return;
        }

        OverlayStatusText = UseGpuOverlay
            ? "Direct3D 11 硬件加速 · 低延迟粒子与混合模式"
            : "WPF 轻量矢量渲染 · 兼容性优先";
    }

    private void ApplyOverlayConfig()
    {
        UpdateOverlayStatusText();
        if (_overlayPresenter != null)
        {
            _ = _overlayPresenter.ApplySettingsAsync(_configService.Config.MusicOverlay.Clone());
        }
    }

    [RelayCommand]
    private void OpenFluteStudio()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = FluteStudioUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "打开在线长笛工坊失败");
        }
    }

    [RelayCommand]
    private void OpenSkinGallery()
    {
        _shell?.NavigateByKeyCommand.Execute("InstrumentSkins");
    }

    [RelayCommand]
    private void OpenLayoutAdjuster()
    {
        var original = _configService.Config.MusicOverlay.Layout;
        var snapshot = new MusicOverlayLayoutConfig
        {
            X = original.X,
            Y = original.Y,
            Width = original.Width,
            Height = original.Height,
            Scale = original.Scale,
            JudgementLine = original.JudgementLine
        };

        GameWindowState? windowState = _processDetector != null
            ? new GameWindowTracker(_processDetector).Sample()
            : null;

        var dialog = new InstrumentLayoutAdjustWindow(
            snapshot,
            windowState,
            preview =>
            {
                ApplyLayoutValues(preview, save: false);
            });
        if (Application.Current?.MainWindow is { } owner)
        {
            dialog.Owner = owner;
        }

        bool? result = dialog.ShowDialog();
        if (result == true)
        {
            ApplyLayoutValues(dialog.ResultLayout, save: true);
        }
        else
        {
            ApplyLayoutValues(snapshot, save: false);
        }
    }

    [RelayCommand]
    private void ResetLayout()
    {
        ApplyLayoutValues(new MusicOverlayLayoutConfig(), save: true);
    }

    private void ApplyLayoutValues(MusicOverlayLayoutConfig layout, bool save)
    {
        var target = _configService.Config.MusicOverlay.Layout;
        target.X = layout.X;
        target.Y = layout.Y;
        target.Width = layout.Width;
        target.Height = layout.Height;
        target.Scale = layout.Scale;
        target.JudgementLine = layout.JudgementLine;
        if (save)
        {
            _configService.Save();
        }

        OnPropertyChanged(nameof(LayoutScale));
        OnPropertyChanged(nameof(LayoutX));
        OnPropertyChanged(nameof(LayoutY));
        OnPropertyChanged(nameof(LayoutWidth));
        OnPropertyChanged(nameof(LayoutHeight));
        OnPropertyChanged(nameof(JudgementLine));
        ApplyOverlayConfig();
    }

    private DateTime _lastContinuousDetectionTime = DateTime.MinValue;

    private void OnInstrumentDetectionUpdated(InstrumentDetectionResult result)
    {
        long diagnosticPosted = MusicOverlayDiagnostics.Timestamp();
        using var diagnostic = MusicOverlayDiagnostics.Measure(MusicOverlayDiagnostics.Metric.OcrUiInvokeTotalMs);
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            MusicOverlayDiagnostics.Elapsed(MusicOverlayDiagnostics.Metric.OcrUiInvokeQueueMs, diagnosticPosted);
            using var execution = MusicOverlayDiagnostics.Measure(MusicOverlayDiagnostics.Metric.OcrUiInvokeExecuteMs);
            _lastContinuousDetectionTime = DateTime.Now;
            InstrumentStatusText = result.StatusSummary;
            InstrumentStatusColor = result.IsDetected ? "#107C41" : "#D83B01";
        });
    }

    private void CheckInstrumentStatus()
    {
        if (_processDetector == null) return;
        var hwnd = _processDetector.FindMainWindowHandleCached();
        if (hwnd == IntPtr.Zero)
        {
            InstrumentStatusText = "游戏未运行";
            InstrumentStatusColor = "#888888";
            return;
        }

        if (_instrumentDetector == null)
        {
            InstrumentStatusText = "检测器未初始化";
            InstrumentStatusColor = "#888888";
            return;
        }

        // 若截图器正在运行，由触发流实时驱动检测，直接依赖现有触发流，不再调用 CheckGameWindow
        if (_taskManager != null && _taskManager.IsRunning)
        {
            if (_coordinator != null)
            {
                InstrumentStatusText = _coordinator.Status;
                InstrumentStatusColor = _coordinator.Ready ? "#107C41" : "#D83B01";
            }
            else if (_instrumentDetector.LatestResult != null)
            {
                InstrumentStatusText = _instrumentDetector.LatestResult.StatusSummary;
                InstrumentStatusColor = _instrumentDetector.LatestResult.IsDetected ? "#107C41" : "#D83B01";
            }
            return;
        }

        // 若近期（3 秒内）已有连续流（如 CaptureTestWindow）产出结果，直接复用保证绝对同步
        if ((DateTime.Now - _lastContinuousDetectionTime).TotalSeconds < 3.0 && _instrumentDetector.LatestResult != null)
        {
            InstrumentStatusText = _instrumentDetector.LatestResult.StatusSummary;
            InstrumentStatusColor = _instrumentDetector.LatestResult.IsDetected ? "#107C41" : "#D83B01";
            return;
        }

        bool isOpen = _instrumentDetector.CheckGameWindow(hwnd, out _);
        if (_instrumentDetector.LatestResult != null)
        {
            InstrumentStatusText = _instrumentDetector.LatestResult.StatusSummary;
            InstrumentStatusColor = _instrumentDetector.LatestResult.IsDetected ? "#107C41" : "#D83B01";
        }
        else
        {
            string? currentInst = !string.IsNullOrWhiteSpace(_instrumentDetector.LatestResult?.DisplayName)
                ? _instrumentDetector.LatestResult.DisplayName
                : (!string.IsNullOrWhiteSpace(SelectedInstrument) && SelectedInstrument != "全部乐器" ? SelectedInstrument : null);

            if (isOpen)
            {
                InstrumentStatusText = $"{currentInst ?? "乐器"}: 已就绪";
                InstrumentStatusColor = "#107C41";
            }
            else
            {
                InstrumentStatusText = currentInst != null ? $"{currentInst}: 未拿出" : "未检测到乐器";
                InstrumentStatusColor = "#D83B01";
            }
        }
    }

    private bool _isSeeking;

    public double PlaybackSpeed
    {
        get => _playbackService.PlaybackSpeed;
        set
        {
            _playbackService.SetSpeed(value);
            OnPropertyChanged();
        }
    }

    public bool AutoPauseOnFocusLost
    {
        get => _configService.Config.Music.AutoPauseOnFocusLost;
        set
        {
            _configService.Config.Music.AutoPauseOnFocusLost = value;
            _configService.Save();
            OnPropertyChanged();
        }
    }

    public bool AutomaticPlaybackEnabled
    {
        get => _configService.Config.Music.AutomaticPlaybackEnabled;
        set
        {
            if (_configService.Config.Music.AutomaticPlaybackEnabled != value)
            {
                _configService.Config.Music.AutomaticPlaybackEnabled = value;
                if (_coordinator != null)
                {
                    _ = _coordinator.PrepareSessionAsync();
                }
                else
                {
                    _playbackService.SetAutomaticPlayback(value);
                    _configService.Save();
                }
                OnPropertyChanged();
            }
        }
    }

    public int PreparationMs
    {
        get => _configService.Config.Music.PreparationMs;
        set
        {
            if (_configService.Config.Music.PreparationMs != value)
            {
                _configService.Config.Music.PreparationMs = Math.Clamp(value, 0, 10000);
                if (_coordinator != null)
                {
                    _ = _coordinator.PrepareSessionAsync();
                }
                else
                {
                    _playbackService.ConfigurePreparation(_configService.Config.Music.PreparationMs);
                    _configService.Save();
                }
                OnPropertyChanged();
            }
        }
    }

    [RelayCommand]
    private void SetPresetSpeed(string speedStr)
    {
        if (double.TryParse(speedStr, System.Globalization.CultureInfo.InvariantCulture, out var speed))
        {
            PlaybackSpeed = speed;
        }
    }

    private void TryAutoFocusGame()
    {
        if (AutoFocusGameOnPlayback && _processDetector != null && !_processDetector.IsGameForegroundCached())
        {
            _processDetector.ActivateGameWindow();
        }
    }

    [RelayCommand]
    private void BeginSeek()
    {
        _isSeeking = true;
    }

    [RelayCommand]
    private void Scrubbing(double noteIndexVal)
    {
        _isSeeking = true;
        int noteIndex = (int)Math.Round(noteIndexVal);
        CurrentNoteIndex = Math.Clamp(noteIndex, 0, MaximumNoteIndex);

        var timeline = _playbackService.CurrentTimeline;
        if (timeline != null && timeline.Events.Count > 0)
        {
            int idx = Math.Clamp(CurrentNoteIndex, 0, timeline.Events.Count - 1);
            var noteTimeMs = timeline.Events[idx].TimeMs;
            CurrentPosition = noteTimeMs / 1000.0;
            CurrentTimeText = TimeSpan.FromMilliseconds(noteTimeMs).ToString(@"mm\:ss");
        }
        UpdateActiveSection(CurrentNoteIndex);
    }

    [RelayCommand]
    private void Seek(double noteIndexVal)
    {
        // 1. 若当前尚未载入曲目但已选中歌曲，先载入曲目
        if (_playbackService.CurrentTimeline == null && SelectedSong?.Timeline != null)
        {
            _playbackService.LoadTimeline(SelectedSong.Timeline);
            SetupSongDisplay(SelectedSong.Timeline);
        }

        int noteIndex = (int)Math.Round(noteIndexVal);
        noteIndex = Math.Clamp(noteIndex, 0, MaximumNoteIndex);
        CurrentNoteIndex = noteIndex;

        var timeline = _playbackService.CurrentTimeline;
        if (timeline != null && timeline.Events.Count > 0)
        {
            int idx = Math.Clamp(noteIndex, 0, timeline.Events.Count - 1);
            var noteTimeMs = timeline.Events[idx].TimeMs;
            CurrentPosition = noteTimeMs / 1000.0;
            CurrentTimeText = TimeSpan.FromMilliseconds(noteTimeMs).ToString(@"mm\:ss");
        }
        UpdateActiveSection(noteIndex);

        if (_coordinator != null)
        {
            _ = _coordinator.SeekNoteAsync(noteIndex);
            _isSeeking = false;
            return;
        }

        _playbackService.SeekNote(noteIndex);
        _isSeeking = false;

        // 2. 真正的音乐播放器体验：点击进度条任意位置直接开始/继续播放
        if (_playbackService.CurrentTimeline != null && _playbackService.State != PlayerState.Playing)
        {
            if (_processDetector != null && _instrumentDetector != null && _instrumentDetector.IsTemplateLoaded)
            {
                var hwnd = _processDetector.FindMainWindowHandle();
                if (hwnd != IntPtr.Zero && !ConfirmContinuePlayingIfNotReady(hwnd, SelectedSong?.Timeline?.Metadata?.Instrument))
                {
                    return;
                }
            }

            _playbackService.Play();
        }

        // 3. 激活游戏窗口确保按键发送与演奏立即响应
        TryAutoFocusGame();
    }

    [RelayCommand]
    private void SeekSection(SongSectionMarker? section)
    {
        if (section == null) return;
        Log.Information("跳转至段落：{Section} (音符 #{Idx}, 时间 {Time})", section.Name, section.NoteIndex + 1, section.DisplayTime);
        Seek(section.NoteIndex);
    }

    public void UpdateSectionMarkers(PerformanceTimeline? timeline)
    {
        SectionMarkers.Clear();
        if (timeline?.Sections != null)
        {
            foreach (var sec in timeline.Sections)
            {
                SectionMarkers.Add(sec);
            }
        }
        OnPropertyChanged(nameof(HasSections));
        UpdateActiveSection(CurrentNoteIndex);
    }

    private void UpdateActiveSection(int currentNote)
    {
        if (SectionMarkers.Count == 0)
        {
            CurrentSection = null;
            return;
        }

        var active = SectionMarkers.LastOrDefault(s => s.NoteIndex <= currentNote) ?? SectionMarkers[0];
        foreach (var s in SectionMarkers)
        {
            s.IsActive = (s == active);
        }
        CurrentSection = active;
    }

    private void OnPlaybackStateChanged(PlayerState state)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            IsPlaying = state == PlayerState.Playing;
            PlayPauseSymbol = IsPlaying ? SymbolRegular.Pause24 : SymbolRegular.Play24;
        });
    }

    private void OnNotePositionChanged(int currentNote, int totalNotes, double currentSec, double totalSec)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            TotalNotes = Math.Max(1, totalNotes);
            TotalDuration = Math.Max(1.0, totalSec);
            TotalTimeText = TimeSpan.FromSeconds(totalSec).ToString(@"mm\:ss");

            if (!_isSeeking)
            {
                CurrentNoteIndex = Math.Clamp(currentNote, 0, MaximumNoteIndex);
                CurrentPosition = currentSec;
                CurrentTimeText = TimeSpan.FromSeconds(currentSec).ToString(@"mm\:ss");
                UpdateActiveSection(CurrentNoteIndex);
            }
        });
    }

    private void OnPlaybackCompleted()
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            switch (PlaybackMode)
            {
                case MusicPlaybackMode.PlayOnce:
                    Stop();
                    Log.Information("当前歌曲已演奏完毕，单曲播放模式自动停止");
                    break;
                case MusicPlaybackMode.SingleLoop:
                    _playbackService.Seek(0);
                    _playbackService.Play();
                    Log.Information("当前歌曲演奏完毕，单曲循环重新开始");
                    break;
                case MusicPlaybackMode.Shuffle:
                    PlayRandomTrack();
                    break;
                case MusicPlaybackMode.ListLoop:
                default:
                    NextTrack();
                    break;
            }
        });
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (Directory.Exists(SongsDirectory))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = SongsDirectory,
                UseShellExecute = true
            });
        }
    }

    [RelayCommand]
    private void SelectDirectory()
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择曲谱文件夹",
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SongsDirectory = dialog.SelectedPath;
            OnPropertyChanged(nameof(MusicFolderDisplayText));
            OnPropertyChanged(nameof(EmptyLibraryHintText));
            _configService.Config.Music.SongsDirectory = SongsDirectory;
            _configService.Save();
            _ = RefreshSongsAsync();
        }
    }

    [RelayCommand]
    private void DeleteMusicFolder()
    {
        SongsDirectory = string.Empty;
        OnPropertyChanged(nameof(MusicFolderDisplayText));
        OnPropertyChanged(nameof(EmptyLibraryHintText));
        _configService.Config.Music.SongsDirectory = string.Empty;
        _configService.Save();
        Songs.Clear();
        _allSongs.Clear();
        OnPropertyChanged(nameof(SongCountText));
    }

    [RelayCommand]
    private void OpenSettings()
    {
        Log.Information("打开演奏高级设置窗口");
        var win = new BetterPetitPlanet.View.Windows.MusicSettingsWindow(this);
        win.Owner = Application.Current?.MainWindow;
        win.ShowDialog();
    }

    [RelayCommand]
    public void CycleInstrument()
    {
        var instruments = AvailableInstruments;
        int currentIndex = instruments.IndexOf(SelectedInstrument);
        int nextIndex = (currentIndex + 1) % instruments.Count;
        SelectedInstrument = instruments[nextIndex];
        Log.Information("切换乐器筛选为: {Instrument}", SelectedInstrument);
    }

    [RelayCommand]
    private void CyclePlaybackMode()
    {
        // 循环顺序：单曲播放(弹完停止) -> 列表循环 -> 单曲循环 -> 随机播放
        PlaybackMode = PlaybackMode switch
        {
            MusicPlaybackMode.PlayOnce => MusicPlaybackMode.ListLoop,
            MusicPlaybackMode.ListLoop => MusicPlaybackMode.SingleLoop,
            MusicPlaybackMode.SingleLoop => MusicPlaybackMode.Shuffle,
            MusicPlaybackMode.Shuffle => MusicPlaybackMode.PlayOnce,
            _ => MusicPlaybackMode.PlayOnce
        };
        Log.Information("切换播放模式为: {Mode} ({ToolTip})", PlaybackMode, PlaybackModeToolTip);
    }

    partial void OnPlaybackModeChanged(MusicPlaybackMode value)
    {
        _configService.Config.Music.PlaybackMode = value;
        _configService.Save();
        UpdatePlaybackModeDisplay(value);
    }

    private void UpdatePlaybackModeDisplay(MusicPlaybackMode mode)
    {
        (PlaybackModeSymbol, PlaybackModeToolTip) = mode switch
        {
            MusicPlaybackMode.PlayOnce => (SymbolRegular.ArrowRight24, "播放模式：单曲播放 (弹完停止)"),
            MusicPlaybackMode.ListLoop => (SymbolRegular.ArrowRepeatAll24, "播放模式：列表循环"),
            MusicPlaybackMode.SingleLoop => (SymbolRegular.ArrowRepeat124, "播放模式：单曲循环"),
            MusicPlaybackMode.Shuffle => (SymbolRegular.ArrowShuffle24, "播放模式：随机播放"),
            _ => (SymbolRegular.ArrowRight24, "播放模式：单曲播放 (弹完停止)")
        };
    }

    [RelayCommand]
    private async Task RefreshSongsAsync()
    {
        int version = System.Threading.Interlocked.Increment(ref _refreshVersion);
        var previousFilePath = SelectedSong?.FilePath;
        IsRefreshing = true;
        try
        {
            OnPropertyChanged(nameof(EmptyLibraryHintText));
            _allSongs.Clear();
            Songs.Clear();

            if (string.IsNullOrWhiteSpace(SongsDirectory) || !Directory.Exists(SongsDirectory))
            {
                return;
            }

            var scores = await _libraryService.ScanAndLoadScoresAsync(SongsDirectory, SelectedInstrument);
            if (version != _refreshVersion)
            {
                return;
            }

            foreach (var timeline in scores)
            {
                var durationSpan = TimeSpan.FromMilliseconds(timeline.TotalDurationMs);
                var item = new SongItemViewModel
                {
                    Title = timeline.Metadata.Title,
                    Artist = string.IsNullOrWhiteSpace(timeline.Metadata.Artist) ? "未知艺术家" : timeline.Metadata.Artist,
                    Instrument = timeline.Metadata.Instrument,
                    Format = string.IsNullOrWhiteSpace(timeline.SourceFormat) ? ScoreSourceFormats.PetitJson : timeline.SourceFormat,
                    Duration = durationSpan.ToString(@"mm\:ss"),
                    Bpm = timeline.Metadata.Bpm,
                    FilePath = timeline.FilePath,
                    Timeline = timeline
                };
                _allSongs.Add(item);
            }

            ApplyFilter();

            if (!string.IsNullOrWhiteSpace(previousFilePath))
            {
                var matched = Songs.FirstOrDefault(s => string.Equals(s.FilePath, previousFilePath, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    SelectedSong = matched;
                }
            }
        }
        finally
        {
            if (version == _refreshVersion)
            {
                IsRefreshing = false;
            }
        }
    }

    private void ApplyFilter()
    {
        Songs.Clear();
        var query = _allSongs.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(SelectedFormat) && SelectedFormat != "全部格式")
        {
            query = query.Where(s => string.Equals(s.Format, SelectedFormat, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            query = query.Where(s =>
                s.Title.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                s.Artist.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var s in query)
        {
            Songs.Add(s);
        }
        OnPropertyChanged(nameof(SongCountText));
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private void SetupSongDisplay(PerformanceTimeline timeline)
    {
        CurrentSongTitle = timeline.Metadata.Title;
        CurrentSongArtist = string.IsNullOrWhiteSpace(timeline.Metadata.Artist) ? "未知艺术家" : timeline.Metadata.Artist;
        var formatLabel = string.IsNullOrWhiteSpace(timeline.SourceFormat) ? ScoreSourceFormats.PetitJson : timeline.SourceFormat;
        CurrentSongSubtitle = $"{formatLabel} · {timeline.Metadata.Instrument}";
        TotalNotes = Math.Max(1, timeline.Events.Count);
        CurrentNoteIndex = 0;
        CurrentPosition = 0;
        CurrentTimeText = "00:00";
        TotalDuration = Math.Max(1.0, timeline.TotalDurationMs / 1000.0);
        TotalTimeText = TimeSpan.FromMilliseconds(timeline.TotalDurationMs).ToString(@"mm\:ss");
        UpdateSectionMarkers(timeline);
    }

    private async Task StartTimelineAsync()
    {
        try
        {
            if (_coordinator != null)
            {
                await _coordinator.PrepareSessionAsync();
                await _coordinator.StartTimelineAsync();
                InstrumentStatusText = _coordinator.Status;
            }
            else
            {
                _playbackService.Play();
            }
        }
        catch (Exception ex)
        {
            InstrumentStatusText = ex.Message;
            Log.Warning(ex, "Music page timeline start failed");
        }
    }

    [RelayCommand]
    private async Task PlaySelected(SongItemViewModel? song)
    {
        var target = song ?? SelectedSong;
        if (target?.Timeline != null)
        {
            if (_coordinator != null)
            {
                _coordinator.LoadTimeline(target.Timeline);
                SetupSongDisplay(target.Timeline);
                await StartTimelineAsync();
                return;
            }

            if (_processDetector != null && _instrumentDetector != null && _instrumentDetector.IsTemplateLoaded)
            {
                var hwnd = _processDetector.FindMainWindowHandle();
                if (hwnd != IntPtr.Zero)
                {
                    if (!ConfirmContinuePlayingIfNotReady(hwnd, target.Timeline.Metadata?.Instrument))
                    {
                        return;
                    }
                }
            }

            _playbackService.LoadTimeline(target.Timeline);
            SetupSongDisplay(target.Timeline);
            _playbackService.Play();
            TryAutoFocusGame();
        }
    }

    private bool ConfirmContinuePlayingIfNotReady(IntPtr hwnd, string? targetInstrument = null)
    {
        if (_instrumentDetector == null || !_instrumentDetector.IsTemplateLoaded)
        {
            return true;
        }

        bool isOpen = _instrumentDetector.CheckGameWindow(hwnd, out _);
        var latest = _instrumentDetector.LatestResult;

        // 画面有乐器且与目标曲谱乐器一致时方可直接放行；若乐器不匹配，继续弹窗提示
        if (isOpen && latest != null && (string.IsNullOrWhiteSpace(targetInstrument) ||
            MusicReadinessGate.MatchesInstrument(targetInstrument, latest.InstrumentId, latest.DisplayName)))
        {
            return true;
        }

        string instrumentName = !string.IsNullOrWhiteSpace(targetInstrument)
            ? targetInstrument
            : (!string.IsNullOrWhiteSpace(SelectedSong?.Timeline?.Metadata?.Instrument)
                ? SelectedSong.Timeline.Metadata.Instrument
                : (!string.IsNullOrWhiteSpace(SelectedInstrument) && SelectedInstrument != "全部乐器" ? SelectedInstrument : "乐器"));

        // 弹窗提示：右边是确定按钮，继续演奏在最左边按钮
        var dialog = new BetterPetitPlanet.View.Windows.InstrumentNotReadyDialog(instrumentName)
        {
            Owner = Application.Current?.MainWindow
        };
        bool? dialogResult = dialog.ShowDialog();
        return dialogResult == true;
    }

    partial void OnSelectedSongChanged(SongItemViewModel? value)
    {
        if (value?.Timeline != null)
        {
            _libraryService.SyncCurrentSong(value.FilePath);
            if (_coordinator != null) _coordinator.LoadTimeline(value.Timeline);
            else _playbackService.LoadTimeline(value.Timeline);
            SetupSongDisplay(value.Timeline);
        }
    }

    [RelayCommand]
    private async Task TogglePlay()
    {
        if (_playbackService.CurrentTimeline == null && SelectedSong != null)
        {
            if (_coordinator != null) _coordinator.LoadTimeline(SelectedSong.Timeline);
            else _playbackService.LoadTimeline(SelectedSong.Timeline);
            SetupSongDisplay(SelectedSong.Timeline);
        }

        if (_coordinator != null)
        {
            await _coordinator.ToggleTimelineAsync();
            return;
        }

        if (_playbackService.State != PlayerState.Playing)
        {
            if (_processDetector != null && _instrumentDetector != null && _instrumentDetector.IsTemplateLoaded)
            {
                var hwnd = _processDetector.FindMainWindowHandle();
                if (hwnd != IntPtr.Zero)
                {
                    if (!ConfirmContinuePlayingIfNotReady(hwnd, SelectedSong?.Timeline?.Metadata?.Instrument))
                    {
                        return;
                    }
                }
            }
            TryAutoFocusGame();
        }

        _playbackService.TogglePlayPause();
    }

    [RelayCommand]
    private void PreviousTrack()
    {
        var prev = _libraryService.GetPreviousSong();
        if (prev != null)
        {
            if (_coordinator != null)
            {
                _coordinator.LoadTimeline(prev);
                SetupSongDisplay(prev);
                _ = StartTimelineAsync();
            }
            else
            {
                _playbackService.LoadTimeline(prev);
                SetupSongDisplay(prev);
                _playbackService.Play();
                TryAutoFocusGame();
            }
        }
    }

    [RelayCommand]
    private void NextTrack()
    {
        var next = PlaybackMode == MusicPlaybackMode.Shuffle
            ? _libraryService.GetRandomSong()
            : _libraryService.GetNextSong();

        if (next != null)
        {
            if (_coordinator != null)
            {
                _coordinator.LoadTimeline(next);
                SetupSongDisplay(next);
                _ = StartTimelineAsync();
            }
            else
            {
                _playbackService.LoadTimeline(next);
                SetupSongDisplay(next);
                _playbackService.Play();
                TryAutoFocusGame();
            }
        }
    }

    private void PlayRandomTrack()
    {
        var randomSong = _libraryService.GetRandomSong();
        if (randomSong != null)
        {
            if (_coordinator != null)
            {
                _coordinator.LoadTimeline(randomSong);
                SetupSongDisplay(randomSong);
                _ = StartTimelineAsync();
            }
            else
            {
                _playbackService.LoadTimeline(randomSong);
                SetupSongDisplay(randomSong);
                _playbackService.Play();
                TryAutoFocusGame();
            }
        }
    }

    [RelayCommand]
    private void Stop()
    {
        if (_coordinator != null) _coordinator.StopTimeline();
        else _playbackService.Stop();
        CurrentPosition = 0;
        CurrentNoteIndex = 0;
        CurrentTimeText = "00:00";
    }

    partial void OnIsMouseInputChanged(bool value)
    {
        _configService.Config.Music.InputMode = value ? MusicInputMode.Mouse : MusicInputMode.Keyboard;
        _configService.Save();
        OnPropertyChanged(nameof(InputModeDisplayText));
    }

    partial void OnSelectedInstrumentChanged(string value)
    {
        var normalized = NormalizeInstrumentSelection(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            SelectedInstrument = normalized;
            return;
        }
        _configService.Config.Music.SelectedInstrument = normalized;
        _configService.Save();
        _ = RefreshSongsAsync();
    }

    partial void OnSelectedFormatChanged(string value)
    {
        var normalized = NormalizeFormatSelection(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            SelectedFormat = normalized;
            return;
        }
        _configService.Config.Music.SelectedFormat = normalized;
        _configService.Save();
        ApplyFilter();
    }

    private string NormalizeInstrumentSelection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "全部乐器";
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "全部乐器", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "全部", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
        {
            return "全部乐器";
        }

        if (AvailableInstruments.Contains(trimmed))
        {
            return trimmed;
        }

        if (BetterPetitPlanet.GameTask.Music.Instrument.InstrumentRegistry.Default.TryGetProfile(trimmed, out var profile) &&
            profile != null &&
            AvailableInstruments.Contains(profile.DisplayName))
        {
            return profile.DisplayName;
        }

        return "全部乐器";
    }

    private string NormalizeFormatSelection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "全部格式";
        }

        var trimmed = value.Trim();
        if (AvailableFormats.Contains(trimmed))
        {
            return trimmed;
        }

        return "全部格式";
    }
}
