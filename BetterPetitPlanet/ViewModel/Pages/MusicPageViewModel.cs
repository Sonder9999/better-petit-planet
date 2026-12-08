using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.GameTask.Music.Rendering;
using BetterPetitPlanet.GameTask.Music.Service;
using BetterPetitPlanet.View.Windows;
using BetterPetitPlanet.ViewModel.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.ViewModel.Pages;

public sealed class SongItemViewModel : ObservableObject
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Instrument { get; set; } = string.Empty;
    public string Duration { get; set; } = "00:00";

    /// <summary>曲谱格式，用于按格式筛选。目前仅支持 Petit JSON。</summary>
    public string Format { get; set; } = "Petit JSON";

    public double Bpm { get; set; } = 120.0;
    public string FilePath { get; set; } = string.Empty;
    public PerformanceTimeline Timeline { get; set; } = null!;
}

public partial class MusicPageViewModel : ObservableObject, IDisposable
{

    private readonly IConfigService _configService;
    private readonly MusicLibraryService _libraryService;
    private readonly MusicPlaybackService _playbackService;
    private readonly GameProcessDetector? _processDetector;
    private readonly InstrumentDetector? _instrumentDetector;
    private readonly GameTaskManager? _taskManager;
    private readonly MusicSessionCoordinator? _coordinator;
    private readonly DispatcherTimer? _instrumentCheckTimer;

    // 事件处理器/定时器 Tick 需要保留引用才能正确取消订阅
    private readonly Action _nextTrackHandler;
    private readonly Action _previousTrackHandler;
    private readonly Action? _coordinatorChangedHandler;
    private readonly EventHandler? _instrumentTimerTickHandler;

    // 文件变更监听
    private FileSystemWatcher? _songsWatcher;
    private DispatcherTimer? _watcherDebounceTimer;
    private const int WatcherDebounceMilliseconds = 600;

    private bool _disposed;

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
    private string _currentSongSubtitle = "PetitMusic JSON · --";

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

    public bool IsWatcherEnabled
    {
        get => _configService.Config.Music.WatcherEnabled;
        set
        {
            if (_configService.Config.Music.WatcherEnabled == value) return;
            _configService.Config.Music.WatcherEnabled = value;
            _configService.Save();

            if (value) TryStartSongsWatcher();
            else StopSongsWatcher();

            OnPropertyChanged();
        }
    }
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

    public string MusicFolderDisplayText => string.IsNullOrWhiteSpace(SongsDirectory) ? "尚未选择目录" : SongsDirectory;
    public string EmptyLibraryHintText => string.IsNullOrWhiteSpace(SongsDirectory) || !Directory.Exists(SongsDirectory)
        ? "尚未选择有效的曲谱目录，点击右上角“选择目录”导入乐谱"
        : "当前目录下未找到可识别的 Petit JSON 曲谱（暂仅支持专用 JSON 格式），或已被当前筛选条件隐藏";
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
    public ObservableCollection<string> AvailableFormats { get; } = ["全部格式", "Petit JSON"];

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
        MusicSessionCoordinator? coordinator = null)
    {
        _configService = configService;
        _libraryService = libraryService;
        _playbackService = playbackService;
        _processDetector = processDetector;
        _instrumentDetector = instrumentDetector;
        _taskManager = taskManager;
        _coordinator = coordinator;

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

        _nextTrackHandler = () => RunOnUiThread(() => FireAndForget(NextTrack(), "下一首"));
        _previousTrackHandler = () => RunOnUiThread(() => FireAndForget(PreviousTrack(), "上一首"));
        _playbackService.NextTrackRequested += _nextTrackHandler;
        _playbackService.PreviousTrackRequested += _previousTrackHandler;

        if (_instrumentDetector != null)
        {
            _instrumentDetector.DetectionUpdated += OnInstrumentDetectionUpdated;
        }

        if (_coordinator != null)
        {
            _coordinatorChangedHandler = () => RunOnUiThread(() =>
            {
                InstrumentStatusText = _coordinator.Status;
                InstrumentStatusColor = _coordinator.Ready ? "#107C41" : "#D83B01";
            });
            _coordinator.Changed += _coordinatorChangedHandler;
        }

        if (_processDetector != null && _instrumentDetector != null)
        {
            _instrumentCheckTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2.5)
            };
            _instrumentTimerTickHandler = (s, e) =>
            {
                try
                {
                    CheckInstrumentStatus();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "乐器状态检测 Tick 失败");
                }
            };
            _instrumentCheckTimer.Tick += _instrumentTimerTickHandler;
            _instrumentCheckTimer.Start();

            try
            {
                CheckInstrumentStatus();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "初始乐器状态检测失败");
            }
        }

        // 初始化时尝试启动监听；若目录无效则跳过
        TryStartSongsWatcher();

        FireAndForget(RefreshSongsAsync(), "初始加载曲库");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _playbackService.StateChanged -= OnPlaybackStateChanged;
        _playbackService.NotePositionChanged -= OnNotePositionChanged;
        _playbackService.PlaybackCompleted -= OnPlaybackCompleted;
        _playbackService.NextTrackRequested -= _nextTrackHandler;
        _playbackService.PreviousTrackRequested -= _previousTrackHandler;

        if (_instrumentDetector != null)
        {
            _instrumentDetector.DetectionUpdated -= OnInstrumentDetectionUpdated;
        }

        if (_coordinator != null && _coordinatorChangedHandler != null)
        {
            _coordinator.Changed -= _coordinatorChangedHandler;
        }

        if (_instrumentCheckTimer != null)
        {
            _instrumentCheckTimer.Stop();
            if (_instrumentTimerTickHandler != null)
            {
                _instrumentCheckTimer.Tick -= _instrumentTimerTickHandler;
            }
        }

        StopSongsWatcher();

        if (_watcherDebounceTimer != null)
        {
            _watcherDebounceTimer.Stop();
            _watcherDebounceTimer.Tick -= OnWatcherDebounceTick;
            _watcherDebounceTimer = null;
        }
    }

    // ---------------------------------------------------------------------
    // 文件变更监听
    // ---------------------------------------------------------------------

    private void TryStartSongsWatcher()
    {
        StopSongsWatcher();

        // 开关关闭时不启动监听
        if (!_configService.Config.Music.WatcherEnabled)
        {
            return;
        }

        var path = SongsDirectory;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(path, "*.json")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName
                             | NotifyFilters.DirectoryName
                             | NotifyFilters.LastWrite,
                EnableRaisingEvents = false
            };

            watcher.Created += OnSongsWatcherChanged;
            watcher.Deleted += OnSongsWatcherChanged;
            watcher.Changed += OnSongsWatcherChanged;
            watcher.Renamed += OnSongsWatcherRenamed;
            watcher.Error += OnSongsWatcherError;
            watcher.EnableRaisingEvents = true;

            _songsWatcher = watcher;
            Log.Information("已启动曲谱目录监听：{Path}", path);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "启动曲谱目录监听失败：{Path}", path);
        }
    }

    private void StopSongsWatcher()
    {
        var watcher = _songsWatcher;
        _songsWatcher = null;
        if (watcher == null) return;

        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnSongsWatcherChanged;
            watcher.Deleted -= OnSongsWatcherChanged;
            watcher.Changed -= OnSongsWatcherChanged;
            watcher.Renamed -= OnSongsWatcherRenamed;
            watcher.Error -= OnSongsWatcherError;
            watcher.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "停止曲谱目录监听失败");
        }
    }

    private void OnSongsWatcherChanged(object sender, FileSystemEventArgs e)
    {
        if (!IsRelevantJsonPath(e.FullPath)) return;
        ScheduleWatcherRefresh();
    }

    private void OnSongsWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (!IsRelevantJsonPath(e.OldFullPath) && !IsRelevantJsonPath(e.FullPath)) return;
        ScheduleWatcherRefresh();
    }

    private void OnSongsWatcherError(object sender, ErrorEventArgs e)
    {
        Log.Warning(e.GetException(), "曲谱目录监听出错，将重建监听并全量刷新");
        RunOnUiThread(() =>
        {
            if (_disposed) return;
            // 缓冲区溢出等情况下，watcher 状态可能不可靠，重建以恢复
            TryStartSongsWatcher();
            ScheduleWatcherRefresh(immediate: true);
        });
    }

    private static bool IsRelevantJsonPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>切换到 UI 线程做防抖，避免同一批文件变更触发多次扫描。</summary>
    private void ScheduleWatcherRefresh(bool immediate = false)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;

            if (_watcherDebounceTimer == null)
            {
                _watcherDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(WatcherDebounceMilliseconds)
                };
                _watcherDebounceTimer.Tick += OnWatcherDebounceTick;
            }

            _watcherDebounceTimer.Stop();
            if (immediate)
            {
                OnWatcherDebounceTick(null, EventArgs.Empty);
            }
            else
            {
                _watcherDebounceTimer.Start();
            }
        });
    }

    private void OnWatcherDebounceTick(object? sender, EventArgs e)
    {
        _watcherDebounceTimer?.Stop();
        if (_disposed) return;

        // 刷新进行中则稍后重试，确保最后一次文件变更被应用
        if (IsRefreshing)
        {
            _watcherDebounceTimer?.Start();
            return;
        }

        Log.Information("检测到曲谱目录变更，自动刷新曲库");
        FireAndForget(RefreshSongsAsync(), "文件变更刷新曲库");
    }

    // ---------------------------------------------------------------------
    // UI 调度 / 异步异常辅助
    // ---------------------------------------------------------------------

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            try { action(); }
            catch (Exception ex) { Log.Error(ex, "UI 更新失败"); }
            return;
        }

        dispatcher.InvokeAsync(() =>
        {
            try { action(); }
            catch (Exception ex) { Log.Error(ex, "UI 更新失败"); }
        });
    }

    private static async void FireAndForget(Task task, string operation)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Operation} 执行失败", operation);
        }
    }

    // ---------------------------------------------------------------------
    // 乐器状态
    // ---------------------------------------------------------------------

    private DateTime _lastContinuousDetectionTime = DateTime.MinValue;
    private DateTime _lastOcrUiPostTime = DateTime.MinValue;

    private void OnInstrumentDetectionUpdated(InstrumentDetectionResult result)
    {
        // 对高频 OCR 结果做简单节流，避免 UI 队列堆积
        var now = DateTime.Now;
        if ((now - _lastOcrUiPostTime).TotalMilliseconds < 50)
        {
            return;
        }
        _lastOcrUiPostTime = now;

        long postedTimestamp = MusicOverlayDiagnostics.Timestamp();
        RunOnUiThread(() =>
        {
            try
            {
                MusicOverlayDiagnostics.Elapsed(MusicOverlayDiagnostics.Metric.OcrUiInvokeQueueMs, postedTimestamp);
                using (MusicOverlayDiagnostics.Measure(MusicOverlayDiagnostics.Metric.OcrUiInvokeExecuteMs))
                {
                    _lastContinuousDetectionTime = DateTime.Now;
                    InstrumentStatusText = result.StatusSummary;
                    InstrumentStatusColor = result.IsDetected ? "#107C41" : "#D83B01";
                }
            }
            finally
            {
                // 从入队到 UI 执行完成的总耗时
                MusicOverlayDiagnostics.Elapsed(MusicOverlayDiagnostics.Metric.OcrUiInvokeTotalMs, postedTimestamp);
            }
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

        // 若截图器未启动且游戏在运行，自动启动截图器以持续提供实时 OCR 画面流
        if (_taskManager != null && !_taskManager.IsRunning && _processDetector.IsGameRunningCached())
        {
            _taskManager.StartWithCachedTarget();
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

    // ---------------------------------------------------------------------
    // 可绑定配置
    // ---------------------------------------------------------------------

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
            if (_configService.Config.Music.AutomaticPlaybackEnabled == value) return;

            _configService.Config.Music.AutomaticPlaybackEnabled = value;
            _configService.Save();

            if (_coordinator != null)
            {
                FireAndForget(_coordinator.PrepareSessionAsync(), "准备演奏会话");
            }
            else
            {
                _playbackService.SetAutomaticPlayback(value);
            }

            OnPropertyChanged();
        }
    }

    public int PreparationMs
    {
        get => _configService.Config.Music.PreparationMs;
        set
        {
            var clamped = Math.Clamp(value, 0, 10000);
            if (_configService.Config.Music.PreparationMs == clamped) return;

            _configService.Config.Music.PreparationMs = clamped;
            _configService.Save();

            if (_coordinator != null)
            {
                FireAndForget(_coordinator.PrepareSessionAsync(), "准备演奏会话");
            }
            else
            {
                _playbackService.ConfigurePreparation(clamped);
            }

            OnPropertyChanged();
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

    // ---------------------------------------------------------------------
    // 播放门面：统一 coordinator / playbackService
    // ---------------------------------------------------------------------

    private void LoadTimelineForService(PerformanceTimeline timeline)
    {
        if (timeline == null) return;
        if (_coordinator != null) _coordinator.LoadTimeline(timeline);
        else _playbackService.LoadTimeline(timeline);
    }

    private async Task PlayTimelineAsync(PerformanceTimeline timeline, SongItemViewModel? item = null)
    {
        if (timeline == null) return;

        if (item != null && !ReferenceEquals(SelectedSong, item))
        {
            // 触发 OnSelectedSongChanged 完成 Load + Setup
            SelectedSong = item;
        }
        else
        {
            LoadTimelineForService(timeline);
            SetupSongDisplay(timeline);
        }

        _libraryService.SyncCurrentSong(timeline.FilePath);
        await StartTimelineAsync();
    }

    private bool CheckReadinessFor(PerformanceTimeline? timeline)
    {
        if (timeline == null) return true;
        if (_processDetector == null || _instrumentDetector == null || !_instrumentDetector.IsTemplateLoaded)
        {
            return true;
        }

        var hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero) return true;

        return ConfirmContinuePlayingIfNotReady(hwnd, timeline.Metadata?.Instrument);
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
    private void BeginSeek()
    {
        _isSeeking = true;
    }

    [RelayCommand]
    private void Scrubbing(double noteIndexVal)
    {
        _isSeeking = true;

        var timeline = _playbackService.CurrentTimeline ?? SelectedSong?.Timeline;
        int maxIndex = timeline != null && timeline.Events.Count > 0
            ? timeline.Events.Count - 1
            : MaximumNoteIndex;

        int noteIndex = Math.Clamp((int)Math.Round(noteIndexVal), 0, Math.Max(0, maxIndex));
        CurrentNoteIndex = noteIndex;

        if (timeline != null && timeline.Events.Count > 0)
        {
            var noteTimeMs = timeline.Events[noteIndex].TimeMs;
            CurrentPosition = noteTimeMs / 1000.0;
            CurrentTimeText = TimeSpan.FromMilliseconds(noteTimeMs).ToString(@"mm\:ss");
        }
        UpdateActiveSection(CurrentNoteIndex);
    }

    [RelayCommand]
    private void Seek(double noteIndexVal)
    {
        try
        {
            var timeline = _playbackService.CurrentTimeline ?? SelectedSong?.Timeline;
            if (timeline == null)
            {
                return;
            }

            if (_playbackService.CurrentTimeline == null)
            {
                LoadTimelineForService(timeline);
                SetupSongDisplay(timeline);
            }

            if (timeline.Events.Count == 0)
            {
                return;
            }

            int maxIndex = Math.Max(0, timeline.Events.Count - 1);
            int noteIndex = Math.Clamp((int)Math.Round(noteIndexVal), 0, maxIndex);
            CurrentNoteIndex = noteIndex;

            var noteTimeMs = timeline.Events[noteIndex].TimeMs;
            CurrentPosition = noteTimeMs / 1000.0;
            CurrentTimeText = TimeSpan.FromMilliseconds(noteTimeMs).ToString(@"mm\:ss");
            UpdateActiveSection(noteIndex);

            if (_coordinator != null)
            {
                FireAndForget(_coordinator.SeekNoteAsync(noteIndex), "跳转音符");
                TryAutoFocusGame();
                return;
            }

            _playbackService.SeekNote(noteIndex);

            // 点击进度条任意位置：未播放时直接开始/继续播放
            if (_playbackService.State != PlayerState.Playing)
            {
                if (!CheckReadinessFor(timeline))
                {
                    return;
                }

                _playbackService.Play();
            }

            TryAutoFocusGame();
        }
        finally
        {
            _isSeeking = false;
        }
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

    private void ResetSectionState()
    {
        foreach (var s in SectionMarkers)
        {
            s.IsActive = false;
        }
        CurrentSection = null;
    }

    // ---------------------------------------------------------------------
    // 播放器事件
    // ---------------------------------------------------------------------

    private void OnPlaybackStateChanged(PlayerState state)
    {
        RunOnUiThread(() =>
        {
            IsPlaying = state == PlayerState.Playing;
            PlayPauseSymbol = IsPlaying ? SymbolRegular.Pause24 : SymbolRegular.Play24;
        });
    }

    private void OnNotePositionChanged(int currentNote, int totalNotes, double currentSec, double totalSec)
    {
        RunOnUiThread(() =>
        {
            TotalNotes = Math.Max(1, totalNotes);
            TotalDuration = Math.Max(1.0, totalSec);
            TotalTimeText = TimeSpan.FromSeconds(totalSec).ToString(@"mm\:ss");

            if (_isSeeking) return;

            CurrentNoteIndex = Math.Clamp(currentNote, 0, MaximumNoteIndex);
            CurrentPosition = currentSec;
            CurrentTimeText = TimeSpan.FromSeconds(currentSec).ToString(@"mm\:ss");
            UpdateActiveSection(CurrentNoteIndex);
        });
    }

    private void OnPlaybackCompleted()
    {
        RunOnUiThread(() =>
        {
            _isSeeking = false;

            switch (PlaybackMode)
            {
                case MusicPlaybackMode.PlayOnce:
                    Stop();
                    Log.Information("当前歌曲已演奏完毕，单曲播放模式自动停止");
                    break;

                case MusicPlaybackMode.SingleLoop:
                    if (_playbackService.CurrentTimeline == null)
                    {
                        return;
                    }

                    if (_coordinator != null)
                    {
                        FireAndForget(RestartCurrentTimelineAsync(), "单曲循环");
                    }
                    else
                    {
                        _playbackService.Seek(0);
                        if (CheckReadinessFor(_playbackService.CurrentTimeline))
                        {
                            _playbackService.Play();
                            TryAutoFocusGame();
                        }
                        Log.Information("当前歌曲演奏完毕，单曲循环重新开始");
                    }
                    break;

                case MusicPlaybackMode.Shuffle:
                    FireAndForget(PlayRandomTrackAsync(), "随机播放");
                    break;

                case MusicPlaybackMode.ListLoop:
                default:
                    FireAndForget(NextTrack(), "列表循环下一首");
                    break;
            }
        });
    }

    private async Task RestartCurrentTimelineAsync()
    {
        if (_coordinator == null) return;
        await _coordinator.SeekNoteAsync(0);
        await _coordinator.StartTimelineAsync();
        TryAutoFocusGame();
    }

    // ---------------------------------------------------------------------
    // 文件/目录命令
    // ---------------------------------------------------------------------

    [RelayCommand]
    private void OpenFolder()
    {
        if (!Directory.Exists(SongsDirectory)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = SongsDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "打开曲谱目录失败");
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
            // 属性变更会触发 OnSongsDirectoryChanged（保存配置 + 重建 watcher）
            SongsDirectory = dialog.SelectedPath;
            FireAndForget(RefreshSongsAsync(), "切换曲谱目录");
        }
    }

    [RelayCommand]
    private void DeleteMusicFolder()
    {
        // 先让正在进行的刷新失效，避免旧扫描结果回填
        Interlocked.Increment(ref _refreshVersion);

        // 停止监听，避免目录切换期间频繁触发
        StopSongsWatcher();

        Stop();
        SelectedSong = null;
        SongsDirectory = string.Empty; // 触发 OnSongsDirectoryChanged 保存 + TryStartSongsWatcher（此时为空目录会跳过）

        _allSongs.Clear();
        Songs.Clear();
        SectionMarkers.Clear();
        OnPropertyChanged(nameof(HasSections));
        ResetSectionState();

        CurrentSongTitle = "等待播放";
        CurrentSongArtist = "未选择乐曲";
        CurrentSongSubtitle = "PetitMusic JSON · --";
        TotalNotes = 1;
        CurrentNoteIndex = 0;
        CurrentPosition = 0;
        TotalDuration = 100.0;
        CurrentTimeText = "00:00";
        TotalTimeText = "00:00";
    }

    private bool _isSettingsOpen;

    [RelayCommand]
    private void EditSong(SongItemViewModel? song)
    {
        var target = song ?? SelectedSong;
        if (target == null) return;

        OpenMidiEditor(target.FilePath);
    }

    [RelayCommand]
    private void CreateNewSong()
    {
        OpenMidiEditor(null);
    }

    private void OpenMidiEditor(string? filePath)
    {
        try
        {
            var win = new MidiEditorWindow(
     filePath,
     SongsDirectory,
     loadScoreAsync: async (targetFile, targetDir, ct) =>
     {
         if (string.IsNullOrWhiteSpace(targetFile) || !System.IO.File.Exists(targetFile))
             return new ExternalScoreLoadResult(null);

         try
         {
             var scores = await _libraryService.ScanAndLoadScoresAsync(targetDir ?? string.Empty, "全部乐器", ct);
             var matched = scores.FirstOrDefault(s =>
                 string.Equals(
                     System.IO.Path.GetFullPath(s.FilePath),
                     System.IO.Path.GetFullPath(targetFile),
                     StringComparison.OrdinalIgnoreCase));

             return new ExternalScoreLoadResult(matched);
         }
         catch (System.IO.InvalidDataException ex)
         {
             // 方案 A：同轨道 hold 重叠导致解析失败时，交由原始 JSON 回退载入修复
             var rawJson = await System.IO.File.ReadAllTextAsync(targetFile, ct);
             return new ExternalScoreLoadResult(null, rawJson, ex.Message);
         }
     })
            {
                Owner = Application.Current?.MainWindow
            };

            if (win.ShowDialog() == true)
            {
                // 保存后刷新曲库（避免 watcher 关闭时看不到新文件）
                FireAndForget(RefreshSongsAsync(), "MIDI 编辑器保存后刷新");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "打开 MIDI 编辑器失败");
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (_isSettingsOpen) return;
        _isSettingsOpen = true;

        try
        {
            Log.Information("打开演奏高级设置窗口");
            var win = new BetterPetitPlanet.View.Windows.MusicSettingsWindow(this)
            {
                Owner = Application.Current?.MainWindow
            };
            win.ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "打开演奏设置窗口失败");
        }
        finally
        {
            _isSettingsOpen = false;
        }
    }

    // ---------------------------------------------------------------------
    // 筛选 / 刷新
    // ---------------------------------------------------------------------

    [RelayCommand]
    private async Task RefreshSongsAsync()
    {
        int version = Interlocked.Increment(ref _refreshVersion);
        IsRefreshing = true;

        try
        {
            OnPropertyChanged(nameof(EmptyLibraryHintText));

            // 记忆当前选中路径，刷新后尝试恢复（避免 watcher 触发刷新时打断用户）
            var previousSelectedPath = SelectedSong?.FilePath;

            _allSongs.Clear();
            Songs.Clear();
            SelectedSong = null;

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
                    Duration = durationSpan.ToString(@"mm\:ss"),
                    Format = "Petit JSON",
                    Bpm = timeline.Metadata.Bpm,
                    FilePath = timeline.FilePath,
                    Timeline = timeline
                };
                _allSongs.Add(item);
            }

            ApplyFilter();

            // 若之前选中的歌仍然存在（且未被过滤器隐藏），恢复选中
            if (!string.IsNullOrEmpty(previousSelectedPath))
            {
                var restored = FindSongByPath(previousSelectedPath);
                if (restored != null && Songs.Contains(restored))
                {
                    SelectedSong = restored;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "刷新曲库失败");
            InstrumentStatusText = $"刷新曲库失败：{ex.Message}";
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

        if (!string.IsNullOrWhiteSpace(SelectedFormat) &&
            !string.Equals(SelectedFormat, "全部格式", StringComparison.OrdinalIgnoreCase))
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
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnSongsDirectoryChanged(string value)
    {
        OnPropertyChanged(nameof(MusicFolderDisplayText));
        OnPropertyChanged(nameof(EmptyLibraryHintText));

        _configService.Config.Music.SongsDirectory = value;
        _configService.Save();

        // 目录切换时重建监听
        TryStartSongsWatcher();
    }

    private void SetupSongDisplay(PerformanceTimeline timeline)
    {
        CurrentSongTitle = timeline.Metadata.Title;
        CurrentSongArtist = string.IsNullOrWhiteSpace(timeline.Metadata.Artist) ? "未知艺术家" : timeline.Metadata.Artist;
        CurrentSongSubtitle = $"PetitMusic JSON · {timeline.Metadata.Instrument}";
        TotalNotes = Math.Max(1, timeline.Events.Count);
        CurrentNoteIndex = 0;
        CurrentPosition = 0;
        CurrentTimeText = "00:00";
        TotalDuration = Math.Max(1.0, timeline.TotalDurationMs / 1000.0);
        TotalTimeText = TimeSpan.FromMilliseconds(timeline.TotalDurationMs).ToString(@"mm\:ss");
        UpdateSectionMarkers(timeline);
    }

    [RelayCommand]
    private async Task PlaySelected(SongItemViewModel? song)
    {
        var target = song ?? SelectedSong;
        if (target?.Timeline == null) return;

        if (!CheckReadinessFor(target.Timeline))
        {
            return;
        }

        await PlayTimelineAsync(target.Timeline, target);
        TryAutoFocusGame();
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
        if (value?.Timeline == null) return;

        _libraryService.SyncCurrentSong(value.FilePath);

        // 若选中的就是当前正在播放的歌（例如刷新后恢复选中），不重置播放位置
        var currentTimeline = _playbackService.CurrentTimeline;
        if (currentTimeline != null &&
            string.Equals(currentTimeline.FilePath, value.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        LoadTimelineForService(value.Timeline);
        SetupSongDisplay(value.Timeline);
    }

    [RelayCommand]
    private async Task TogglePlay()
    {
        if (_playbackService.CurrentTimeline == null && SelectedSong?.Timeline != null)
        {
            LoadTimelineForService(SelectedSong.Timeline);
            SetupSongDisplay(SelectedSong.Timeline);
        }

        if (_playbackService.CurrentTimeline == null) return;

        if (_playbackService.State != PlayerState.Playing)
        {
            if (!CheckReadinessFor(_playbackService.CurrentTimeline))
            {
                return;
            }
            TryAutoFocusGame();
        }

        if (_coordinator != null)
        {
            await _coordinator.ToggleTimelineAsync();
            return;
        }

        _playbackService.TogglePlayPause();
    }

    private SongItemViewModel? FindSongByPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return _allSongs.FirstOrDefault(s =>
            string.Equals(s.FilePath, path, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private async Task PreviousTrack()
    {
        var prev = _libraryService.GetPreviousSong();
        if (prev == null) return;

        var item = FindSongByPath(prev.FilePath);
        await PlayTimelineAsync(prev, item);
        TryAutoFocusGame();
    }

    [RelayCommand]
    private async Task NextTrack()
    {
        var next = PlaybackMode == MusicPlaybackMode.Shuffle
            ? _libraryService.GetRandomSong()
            : _libraryService.GetNextSong();

        if (next == null) return;

        var item = FindSongByPath(next.FilePath);
        await PlayTimelineAsync(next, item);
        TryAutoFocusGame();
    }

    private async Task PlayRandomTrackAsync()
    {
        var randomSong = _libraryService.GetRandomSong();
        if (randomSong == null) return;

        var item = FindSongByPath(randomSong.FilePath);
        await PlayTimelineAsync(randomSong, item);
        TryAutoFocusGame();
    }

    [RelayCommand]
    private void Stop()
    {
        if (_coordinator != null) _coordinator.StopTimeline();
        else _playbackService.Stop();

        _isSeeking = false;
        CurrentPosition = 0;
        CurrentNoteIndex = 0;
        CurrentTimeText = "00:00";
        ResetSectionState();
    }

    // ---------------------------------------------------------------------
    // 输入/筛选配置
    // ---------------------------------------------------------------------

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
        FireAndForget(RefreshSongsAsync(), "切换乐器刷新曲库");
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