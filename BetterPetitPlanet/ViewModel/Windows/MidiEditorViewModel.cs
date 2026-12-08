using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.GameTask.Music.Instrument;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.GameTask.Music.Service;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace BetterPetitPlanet.ViewModel.Windows;

public sealed class InstrumentOption
{
    public string Id { get; }
    public string DisplayName { get; }

    public InstrumentOption(string id, string displayName)
    {
        Id = id;
        DisplayName = displayName;
    }

    public override string ToString() => DisplayName;
}

public sealed record ExternalScoreLoadResult(
    PerformanceTimeline? Timeline,
    string? RawJsonText = null,
    string? ParseWarning = null);

public sealed partial class MidiEditorViewModel : ObservableObject, IDisposable
{
    private readonly string? _originalPath;
    private readonly string? _songsDirectory;
    private readonly Func<string?, string?, CancellationToken, Task<ExternalScoreLoadResult>>? _loadScoreAsync;
    private readonly RecorderSynthEngine _synth = new();
    private readonly DispatcherTimer _playbackTimer;

    private PerformanceTimeline _timeline = PerformanceTimeline.Empty;
    private JObject? _originalJson;
    private readonly Dictionary<PerformanceEvent, JObject> _rawEventMap = [];
    private readonly List<(int RelativeMs, MusicLane Lane, int DurationMs, MusicNoteKind Kind, string? Lyric, string Chord)> _clipboard = [];
    private readonly HashSet<PerformanceEvent> _selectedEvents = [];

    // ★ 录制状态
    private readonly Dictionary<MusicLane, double> _recordingKeyDownMs = new();
    private readonly HashSet<MusicLane> _recordingActive = new();
    private bool _metronomeBeforeRecord;

    private bool _disposed;
    private DateTime _playStartUtc;
    private double _playStartOffsetMs;
    private double _lastScheduledMs;
    private int _lastMetronomeBeatIndex = -1;
    private double _songEndMs;

    public event Action<bool>? RequestClose;

    [ObservableProperty] private string _title = "未命名曲谱";
    [ObservableProperty] private string _artist = "Unknown";
    [ObservableProperty] private InstrumentOption? _selectedInstrument;
    [ObservableProperty] private double _bpm = 120.0;
    [ObservableProperty] private string _timeSignature = "4/4";
    [ObservableProperty] private string _keySignature = "C";
    [ObservableProperty] private string _version = "1.0.0";
    [ObservableProperty] private string _statusMessage = "就绪";
    [ObservableProperty] private string _filePathDisplay = "新文件";

    [ObservableProperty] private PerformanceEvent? _selectedEvent;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _playheadMs;
    [ObservableProperty] private bool _snapEnabled = true;
    [ObservableProperty] private int _gridDivision = 4;
    [ObservableProperty] private double _pixelsPerSecond = 160.0;
    [ObservableProperty] private bool _metronomeEnabled;

    // ★ 录制状态可观察属性
    [ObservableProperty] private bool _isRecording;

    public ObservableCollection<PerformanceEvent> Events { get; } = [];
    public ObservableCollection<InstrumentOption> AvailableInstruments { get; }

    public MusicLane[] AvailableLanes { get; } =
    [
        MusicLane.L,
        MusicLane.K,
        MusicLane.J,
        MusicLane.F,
        MusicLane.D,
        MusicLane.S,
        MusicLane.A,
    ];

    public string EventCountText => $"共 {Events.Count} 个音符 · 已选 {_selectedEvents.Count}";
    public string PlayheadDisplay => FormatTimeDisplay(PlayheadMs);

    public MidiEditorViewModel(
        string? filePath,
        string? songsDirectory,
        Func<string?, string?, CancellationToken, Task<ExternalScoreLoadResult>>? loadScoreAsync = null)
    {
        _originalPath = filePath;
        _songsDirectory = songsDirectory;
        _loadScoreAsync = loadScoreAsync;

        AvailableInstruments = new ObservableCollection<InstrumentOption>(
            InstrumentRegistry.Default.GetAllProfiles()
                .Select(p => new InstrumentOption(p.Id, p.DisplayName))
                .OrderBy(o => o.DisplayName, StringComparer.CurrentCulture));

        SelectedInstrument =
            AvailableInstruments.FirstOrDefault(o => string.Equals(o.Id, "recorder", StringComparison.OrdinalIgnoreCase))
            ?? AvailableInstruments.FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(filePath))
            FilePathDisplay = filePath;

        Events.CollectionChanged += (_, _) => NotifySelectionChanged();

        _playbackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _playbackTimer.Tick += OnPlaybackTick;
    }

    partial void OnPlayheadMsChanged(double value) => OnPropertyChanged(nameof(PlayheadDisplay));

    partial void OnSelectedEventChanged(PerformanceEvent? value)
    {
        if (value != null && _selectedEvents.Count == 0)
            _selectedEvents.Add(value);
        NotifySelectionChanged();
    }

    public bool IsEventSelected(PerformanceEvent ev) => _selectedEvents.Contains(ev);

    public void SetEventSelection(PerformanceEvent ev, bool selected)
    {
        if (selected) _selectedEvents.Add(ev);
        else _selectedEvents.Remove(ev);
        NotifySelectionChanged();
    }

    public void ClearEventSelection()
    {
        _selectedEvents.Clear();
        NotifySelectionChanged();
    }

    public void ReplaceSelection(IEnumerable<PerformanceEvent> items)
    {
        _selectedEvents.Clear();
        foreach (var item in items) _selectedEvents.Add(item);
        SelectedEvent = _selectedEvents.FirstOrDefault();
        NotifySelectionChanged();
    }

    public IReadOnlyList<PerformanceEvent> GetSelectedEventsOrdered()
    {
        var list = Events.Where(_selectedEvents.Contains).OrderBy(e => e.TimeMs).ToList();
        if (list.Count == 0 && SelectedEvent != null) list.Add(SelectedEvent);
        return list;
    }

    public void NotifySelectionChanged() => OnPropertyChanged(nameof(EventCountText));

    public void AuditionLane(MusicLane lane, int durationMs)
    {
        if (_disposed) return;
        _synth.PlayNote(lane, Math.Clamp(durationMs / 1000.0, 0.08, 1.5));
    }

    /// <summary>停止所有持续音（窗口关闭时由 Window 调用）。</summary>
    public void StopAllSustain()
    {
        _synth.StopAllSustain();
    }

    public void SeekTo(double ms)
    {
        PlayheadMs = Math.Max(0, ms);
        if (IsPlaying)
        {
            _synth.ReleaseAll();
            _playStartUtc = DateTime.UtcNow;
            _playStartOffsetMs = PlayheadMs;
            _lastScheduledMs = PlayheadMs - 0.01;
            _lastMetronomeBeatIndex = -1;
        }
    }

    private string FormatTimeDisplay(double ms)
    {
        double beatMs = 60000.0 / Math.Clamp(Bpm, 30.0, 400.0);
        int beatsPerBar = ParseBeatsPerBar(TimeSignature);
        int totalBeats = (int)Math.Floor(ms / beatMs);
        int bar = totalBeats / beatsPerBar + 1;
        int beat = totalBeats % beatsPerBar + 1;
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"{bar:D2}:{beat}  |  {(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}";
    }

    public static int ParseBeatsPerBar(string? timeSignature)
    {
        if (!string.IsNullOrWhiteSpace(timeSignature))
        {
            var parts = timeSignature.Split('/');
            if (parts.Length >= 1 && int.TryParse(parts[0], out int top) && top is >= 1 and <= 16)
                return top;
        }
        return 4;
    }

    // ============================================================
    // 播放
    // ============================================================

    [RelayCommand]
    private void TogglePlay()
    {
        if (IsPlaying) PausePlayback();
        else StartPlayback();
    }

    [RelayCommand]
    private void StartPlayback()
    {
        if (IsPlaying) return;
        if (Events.Count == 0) return;   // ★ 恢复原来的空曲谱检查

        _songEndMs = Events.Max(e => e.TimeMs + Math.Max(45, e.DurationMs)) + 400;
        if (PlayheadMs >= _songEndMs - 50) PlayheadMs = 0;

        _playStartUtc = DateTime.UtcNow;
        _playStartOffsetMs = PlayheadMs;
        _lastScheduledMs = PlayheadMs - 0.01;
        _lastMetronomeBeatIndex = -1;
        IsPlaying = true;
        _playbackTimer.Start();
    }

    [RelayCommand]
    private void PausePlayback()
    {
        if (!IsPlaying) return;

        // ★ 修复：录制中按暂停视为结束录制，避免 IsRecording 残留
        //   否则用户再次点播放时会因为 OnPlaybackTick 的 !IsRecording 判断跳过节拍调度
        if (IsRecording)
        {
            StopRecording();
            return;
        }

        IsPlaying = false;
        _playbackTimer.Stop();
        _synth.ReleaseAll();
    }

    [RelayCommand]
    private void StopPlayback()
    {
        // 录制中被打断：提交未松开的键，避免丢音
        if (IsRecording && IsPlaying)
        {
            double nowMs = GetCurrentPlaybackMs();
            foreach (var (lane, downMs) in _recordingKeyDownMs.ToList())
                CommitRecordedNote(lane, downMs, nowMs);
            _recordingKeyDownMs.Clear();
            _recordingActive.Clear();
            IsRecording = false;
            MetronomeEnabled = _metronomeBeforeRecord;
        }

        IsPlaying = false;
        _playbackTimer.Stop();
        _synth.StopAllSustain();
        _synth.ReleaseAll();
        PlayheadMs = 0;
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (!IsPlaying || _disposed) return;

        double currentMs = _playStartOffsetMs + (DateTime.UtcNow - _playStartUtc).TotalMilliseconds;
        PlayheadMs = currentMs;

        double lookaheadMs = currentMs + 80.0;

        // 录制中：不调度已生成音符，只让敲击/sustain 发声
        if (!IsRecording)
        {
            foreach (var ev in Events)
            {
                if (ev.TimeMs > _lastScheduledMs && ev.TimeMs <= lookaheadMs)
                {
                    double delaySec = Math.Max(0, (ev.TimeMs - currentMs) / 1000.0);
                    double durSec = Math.Max(0.05, ev.DurationMs / 1000.0);
                    _synth.PlayNote(ev.Lane, durSec, delaySec);
                }
            }
        }

        if (MetronomeEnabled)
        {
            double beatMs = 60000.0 / Math.Clamp(Bpm, 30.0, 400.0);
            int beatIndex = (int)Math.Floor(lookaheadMs / beatMs);
            if (beatIndex > _lastMetronomeBeatIndex)
            {
                _lastMetronomeBeatIndex = beatIndex;
                double beatTimeMs = beatIndex * beatMs;
                if (beatTimeMs >= currentMs - 10)
                {
                    int beatsPerBar = ParseBeatsPerBar(TimeSignature);
                    double delaySec = Math.Max(0, (beatTimeMs - currentMs) / 1000.0);
                    _synth.PlayClick(beatIndex % beatsPerBar == 0, delaySec);
                }
            }
        }

        _lastScheduledMs = lookaheadMs;
        // 录制中不自动停止，必须用户手动点停止
        if (!IsRecording && currentMs >= _songEndMs) StopPlayback();
    }

    // ============================================================
    // 录制（含持续发声）
    // ============================================================

    [RelayCommand]
    private void ToggleRecording()
    {
        if (IsRecording) StopRecording();
        else StartRecording();
    }

    private void StartRecording()
    {
        if (_disposed) return;

        _metronomeBeforeRecord = MetronomeEnabled;
        MetronomeEnabled = true;

        StopPlayback();
        PlayheadMs = 0;

        _recordingKeyDownMs.Clear();
        _recordingActive.Clear();
        _synth.StopAllSustain();
        IsRecording = true;

        StartPlayback();
        StatusMessage = "录音中… 敲击 A S D F J K L 或点虚拟键盘（按住 = Hold，轻点 = Tap），再点一次停止";
    }

    private void StopRecording()
    {
        if (!IsRecording) return;

        double nowMs = GetCurrentPlaybackMs();
        foreach (var (lane, downMs) in _recordingKeyDownMs.ToList())
            CommitRecordedNote(lane, downMs, nowMs);

        _recordingKeyDownMs.Clear();
        _recordingActive.Clear();
        IsRecording = false;

        _synth.StopAllSustain();
        StopPlayback();
        MetronomeEnabled = _metronomeBeforeRecord;

        StatusMessage = $"录音结束，共 {Events.Count} 个音符，按空格回放";
    }

    /// <summary>键盘 / 虚拟键盘统一下压入口。非录制时只发声不记录；录制时同时发声 + 记录按下时刻。</summary>
    public void BeginNotePress(MusicLane lane)
    {
        if (_disposed) return;

        _synth.StartSustain(lane);

        if (!IsRecording) return;
        if (!_recordingActive.Add(lane)) return;

        _recordingKeyDownMs[lane] = GetCurrentPlaybackMs();
    }

    /// <summary>键盘 / 虚拟键盘统一松开入口。停止持续音；录制时提交 Tap 或 Hold。</summary>
    public void EndNotePress(MusicLane lane)
    {
        if (_disposed) return;

        _synth.StopSustain(lane);

        if (!IsRecording) return;
        if (!_recordingActive.Remove(lane)) return;
        if (_recordingKeyDownMs.Remove(lane, out var downMs))
            CommitRecordedNote(lane, downMs, GetCurrentPlaybackMs());
    }

    private void CommitRecordedNote(MusicLane lane, double downMs, double upMs)
    {
        int startMs = Math.Max(0, (int)Math.Round(downMs));
        int durMs = Math.Max(45, (int)Math.Round(upMs - downMs));

        var ev = new PerformanceEvent
        {
            NoteId = Guid.NewGuid().ToString("N")[..8],
            TimeMs = startMs,
            Key = lane.ToString(),
            DurationMs = durMs,
            Kind = durMs > 200 ? MusicNoteKind.Hold : MusicNoteKind.Tap,
            Chord = KeyToChord(lane.ToString()),
        };

        Events.Add(ev);
        SelectedEvent = ev;
        _selectedEvents.Clear();
        _selectedEvents.Add(ev);
        NotifySelectionChanged();
    }

    private double GetCurrentPlaybackMs()
    {
        if (!IsPlaying) return PlayheadMs;
        return _playStartOffsetMs + (DateTime.UtcNow - _playStartUtc).TotalMilliseconds;
    }

    // ============================================================
    // 加载
    // ============================================================

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        if (_loadScoreAsync == null)
        {
            if (Events.Count == 0) AddNote();
            StatusMessage = "新文件：双击钢琴卷帘添加音符，拖动调整键位与时值";
            return;
        }

        try
        {
            StatusMessage = "正在加载曲谱…";
            var loadResult = await _loadScoreAsync(_originalPath, _songsDirectory, cancellationToken);
            if (_disposed) return;

            if (!string.IsNullOrWhiteSpace(loadResult.RawJsonText))
            {
                _originalJson = JObject.Parse(loadResult.RawJsonText);
            }
            else if (!string.IsNullOrWhiteSpace(_originalPath) && File.Exists(_originalPath))
            {
                // 正规加载成功也读取原始 JSON，Save 时才能保留 chord / bar / beat / lyric
                try
                {
                    var raw = await File.ReadAllTextAsync(_originalPath, cancellationToken);
                    _originalJson = JObject.Parse(raw);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "读取原始 JSON 失败（保存时将只输出解析器必需字段）: {Path}", _originalPath);
                }
            }

            if (loadResult.Timeline != null)
            {
                _timeline = loadResult.Timeline;
                ApplyTimeline(_timeline);
                StatusMessage = string.IsNullOrWhiteSpace(loadResult.ParseWarning)
                    ? $"已加载 {Events.Count} 个音符 · 空格播放/暂停，Ctrl+C/V 复制粘贴"
                    : loadResult.ParseWarning;
                return;
            }

            if (_originalJson != null && TryPopulateFromRawJson(_originalJson))
            {
                SelectedEvent = Events[0];
                _selectedEvents.Add(SelectedEvent);
                NotifySelectionChanged();
                StatusMessage = string.IsNullOrWhiteSpace(loadResult.ParseWarning)
                    ? $"已通过原始数据载入 {Events.Count} 个音符（保存时将自动规范化重叠 Hold）"
                    : $"{loadResult.ParseWarning}；已载入 {Events.Count} 个音符供修复";
                return;
            }

            if (Events.Count == 0) AddNote();
            StatusMessage = loadResult.ParseWarning ?? "未获取到可编辑的曲谱数据，已创建空白音符";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "初始化 MIDI 编辑器失败: {Path}", _originalPath);
            StatusMessage = "加载失败：" + ex.Message;
        }
    }

    private void ApplyTimeline(PerformanceTimeline timeline)
    {
        var meta = timeline.Metadata;
        Title = string.IsNullOrWhiteSpace(meta?.Title) ? "未命名曲谱" : meta.Title;
        Artist = string.IsNullOrWhiteSpace(meta?.Artist) ? "Unknown" : meta.Artist;
        SelectedInstrument = ResolveInstrumentOption(meta?.Instrument);
        Bpm = meta?.Bpm is > 0 ? meta.Bpm : 120.0;
        TimeSignature = string.IsNullOrWhiteSpace(meta?.TimeSignature) ? "4/4" : meta.TimeSignature;
        KeySignature = string.IsNullOrWhiteSpace(meta?.Key) ? "C" : meta.Key;
        Version = string.IsNullOrWhiteSpace(meta?.Version) ? "1.0.0" : meta.Version;

        Events.Clear();
        _rawEventMap.Clear();
        _selectedEvents.Clear();

        var sequence = _originalJson?["sequence"] as JArray ?? _originalJson?["Sequence"] as JArray;
        var rawTokens = sequence?.OfType<JObject>().ToList() ?? [];

        var byNoteId = new Dictionary<string, JObject>(StringComparer.Ordinal);
        var byKeyTime = new Dictionary<(string Key, int Time), JObject>();

        if (rawTokens.Count > 0)
        {
            int rawLeadIn = rawTokens.Min(t => GetInt(t, "time_ms", "time", "TimeMs", "Time") ?? 0);
            foreach (var token in rawTokens)
            {
                var id = GetString(token, "note_id", "NoteId");
                if (!string.IsNullOrEmpty(id)) byNoteId.TryAdd(id, token);

                var rawKey = NormalizeLane(GetString(token, "key", "note", "Key", "Note")).ToString();
                int rawTime = GetInt(token, "time_ms", "time", "TimeMs", "Time") ?? 0;

                byKeyTime.TryAdd((rawKey, rawTime), token);
                byKeyTime.TryAdd((rawKey, rawTime - rawLeadIn), token);
            }
        }

        for (int i = 0; i < timeline.Events.Count; i++)
        {
            var ev = timeline.Events[i];
            ev.Key = NormalizeLane(ev.Key).ToString();
            Events.Add(ev);

            JObject? matched = null;
            if (!string.IsNullOrEmpty(ev.NoteId) && byNoteId.TryGetValue(ev.NoteId, out var byId))
                matched = byId;
            else if (byKeyTime.TryGetValue((ev.Key, ev.TimeMs), out var byKt))
                matched = byKt;

            if (matched != null) _rawEventMap[ev] = matched;
        }

        if (Events.Count == 0) AddNote();
        SelectedEvent = Events[0];
        _selectedEvents.Add(SelectedEvent);
        NotifySelectionChanged();
    }

    private bool TryPopulateFromRawJson(JObject root)
    {
        var meta = root["metadata"] as JObject ?? root["Metadata"] as JObject;
        if (meta != null)
        {
            Title = GetString(meta, "title", "Title") ?? "未命名曲谱";
            Artist = GetString(meta, "artist", "Artist") ?? "Unknown";
            SelectedInstrument = ResolveInstrumentOption(GetString(meta, "instrument", "Instrument"));
            Bpm = GetDouble(meta, "bpm", "Bpm") ?? 120.0;
            TimeSignature = GetString(meta, "time_signature", "TimeSignature") ?? "4/4";
            KeySignature = GetString(meta, "key", "Key") ?? "C";
            Version = GetString(meta, "version", "Version") ?? "1.0.0";
        }

        var sequence = root["sequence"] as JArray ?? root["Sequence"] as JArray;
        if (sequence == null) return false;

        Events.Clear();
        _rawEventMap.Clear();
        _selectedEvents.Clear();

        foreach (var token in sequence.OfType<JObject>())
        {
            var lane = NormalizeLane(GetString(token, "key", "note", "Key", "Note"));
            var kindText = GetString(token, "type", "kind", "NoteType");
            var kind = string.Equals(kindText, "hold", StringComparison.OrdinalIgnoreCase)
                ? MusicNoteKind.Hold
                : MusicNoteKind.Tap;

            var ev = new PerformanceEvent
            {
                NoteId = GetString(token, "note_id", "NoteId") ?? Guid.NewGuid().ToString("N")[..8],
                SyncGroupId = GetString(token, "sync_group_id", "SyncGroupId"),
                TimeMs = GetInt(token, "time", "time_ms", "TimeMs", "Time") ?? 0,
                Key = lane.ToString(),
                DurationMs = GetInt(token, "duration", "duration_ms", "DurationMs", "Duration") ?? 150,
                Kind = kind,
                Chord = GetString(token, "chord", "Chord") ?? string.Empty,
                Lyric = GetString(token, "lyric", "Lyric")
            };

            Events.Add(ev);
            _rawEventMap[ev] = token;
        }

        return Events.Count > 0;
    }

    public static MusicLane NormalizeLane(string? raw) => (raw ?? "A").Trim().ToUpperInvariant() switch
    {
        "A" or "C4" or "C5" or "Z" => MusicLane.A,
        "S" or "D4" or "D5" or "X" => MusicLane.S,
        "D" or "E4" or "E5" or "C" => MusicLane.D,
        "F" or "F4" or "F5" or "V" => MusicLane.F,
        "J" or "G4" or "G5" or "B" => MusicLane.J,
        "K" or "A4" or "A5" or "N" => MusicLane.K,
        "L" or "B4" or "B5" or "M" => MusicLane.L,
        _ => MusicLane.A
    };

    private static string KeyToChord(string? key) => (key ?? "").Trim().ToUpperInvariant() switch
    {
        "A" => "1",
        "S" => "2",
        "D" => "3",
        "F" => "4",
        "J" => "5",
        "K" => "6",
        "L" => "7",
        _ => string.Empty
    };

    private InstrumentOption ResolveInstrumentOption(string? instrumentId)
    {
        if (string.IsNullOrWhiteSpace(instrumentId)) instrumentId = "recorder";

        var matched = AvailableInstruments.FirstOrDefault(o =>
            string.Equals(o.Id, instrumentId, StringComparison.OrdinalIgnoreCase));
        if (matched != null) return matched;

        if (InstrumentRegistry.Default.TryGetProfile(instrumentId, out var profile) && profile != null)
        {
            matched = AvailableInstruments.FirstOrDefault(o =>
                string.Equals(o.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;
        }

        var fallback = new InstrumentOption(instrumentId, instrumentId);
        AvailableInstruments.Add(fallback);
        return fallback;
    }

    private static string? GetString(JObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            var token = obj[name];
            if (token != null && token.Type != JTokenType.Null) return token.Value<string>();
        }
        return null;
    }

    private static double? GetDouble(JObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            var token = obj[name];
            if (token != null && token.Type != JTokenType.Null)
            {
                try { return token.Value<double>(); } catch { }
            }
        }
        return null;
    }

    private static int? GetInt(JObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            var token = obj[name];
            if (token != null && token.Type != JTokenType.Null)
            {
                try { return token.Value<int>(); } catch { }
            }
        }
        return null;
    }

    // ============================================================
    // 编辑命令
    // ============================================================

    [RelayCommand]
    private void AddNote()
    {
        int beatMs = (int)Math.Round(60000.0 / Math.Clamp(Bpm, 30.0, 400.0));
        int nextTime = Events.Count == 0 ? (int)Math.Round(PlayheadMs) : Events.Max(e => e.TimeMs + e.DurationMs);

        var ev = new PerformanceEvent
        {
            NoteId = Guid.NewGuid().ToString("N")[..8],
            TimeMs = nextTime,
            Key = nameof(MusicLane.A),
            DurationMs = beatMs,
            Kind = beatMs > 200 ? MusicNoteKind.Hold : MusicNoteKind.Tap
        };

        Events.Add(ev);
        ReplaceSelection([ev]);
        AuditionLane(ev.Lane, ev.DurationMs);
    }

    [RelayCommand]
    private void CopySelectedNotes()
    {
        var selected = GetSelectedEventsOrdered();
        if (selected.Count == 0)
        {
            StatusMessage = "未选中任何音符";
            return;
        }

        int baseTime = selected.Min(e => e.TimeMs);
        _clipboard.Clear();
        foreach (var e in selected)
            _clipboard.Add((e.TimeMs - baseTime, e.Lane, e.DurationMs, e.Kind, e.Lyric, e.Chord));

        StatusMessage = $"已复制 {_clipboard.Count} 个音符（移动播放头后按 Ctrl+V 粘贴）";
    }

    [RelayCommand]
    private void PasteNotes()
    {
        if (_clipboard.Count == 0)
        {
            StatusMessage = "剪贴板为空";
            return;
        }

        int anchorMs = (int)Math.Round(PlayheadMs);
        var pastedList = new List<PerformanceEvent>(_clipboard.Count);

        foreach (var (relMs, lane, durMs, kind, lyric, chord) in _clipboard)
        {
            var pasted = new PerformanceEvent
            {
                NoteId = Guid.NewGuid().ToString("N")[..8],
                TimeMs = Math.Max(0, anchorMs + relMs),
                Key = lane.ToString(),
                DurationMs = durMs,
                Kind = kind,
                Lyric = lyric,
                Chord = chord
            };
            Events.Add(pasted);
            pastedList.Add(pasted);
        }

        ReplaceSelection(pastedList);
        StatusMessage = $"已在 {anchorMs}ms 处粘贴 {pastedList.Count} 个音符";
    }

    [RelayCommand]
    private void SelectAllNotes() => ReplaceSelection(Events);

    [RelayCommand]
    private void RemoveSelectedNote()
    {
        var toRemove = GetSelectedEventsOrdered();
        if (toRemove.Count == 0) return;

        foreach (var ev in toRemove)
        {
            Events.Remove(ev);
            _selectedEvents.Remove(ev);
            _rawEventMap.Remove(ev);
        }

        SelectedEvent = Events.LastOrDefault();
        if (SelectedEvent != null) _selectedEvents.Add(SelectedEvent);
        NotifySelectionChanged();
    }

    [RelayCommand]
    private void ClearNotes()
    {
        StopPlayback();
        Events.Clear();
        _rawEventMap.Clear();
        _selectedEvents.Clear();
        AddNote();
    }

    // ============================================================
    // 保存
    // ============================================================

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_disposed) return;

        string? error = Validate();
        if (error != null)
        {
            StatusMessage = "校验失败：" + error;
            return;
        }

        try
        {
            StatusMessage = "正在保存…";

            var targetPath = _originalPath;
            if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
            {
                if (string.IsNullOrWhiteSpace(_songsDirectory) || !Directory.Exists(_songsDirectory))
                {
                    StatusMessage = "无法保存：未选择有效的曲谱目录";
                    return;
                }

                targetPath = Path.Combine(_songsDirectory, MakeSafeFileName(Title) + ".json");
            }

            var orderedEvents = Events.OrderBy(e => e.TimeMs).ToList();
            NormalizeEventsForParser(orderedEvents);

            _timeline.Events = orderedEvents;
            _timeline.TotalDurationMs = orderedEvents.Count == 0
                ? 0
                : orderedEvents.Max(e => e.TimeMs + Math.Max(45, e.DurationMs));
            _timeline.FilePath = targetPath;

            var root = _originalJson != null ? (JObject)_originalJson.DeepClone() : new JObject();
            var metadata = root["metadata"] as JObject ?? root["Metadata"] as JObject ?? new JObject();
            root.Remove("Metadata");

            metadata["title"] = Title;
            metadata["artist"] = Artist;
            metadata["bpm"] = Bpm;
            metadata["time_signature"] = TimeSignature;
            metadata["instrument"] = SelectedInstrument?.Id ?? "recorder";
            metadata["key"] = KeySignature;
            metadata["version"] = Version;
            root["metadata"] = metadata;

            if (root["key_mapping"] == null && root["KeyMapping"] == null)
            {
                root["key_mapping"] = new JObject
                {
                    ["1"] = "A",
                    ["2"] = "S",
                    ["3"] = "D",
                    ["4"] = "F",
                    ["5"] = "J",
                    ["6"] = "K",
                    ["7"] = "L",
                    ["do"] = "A",
                    ["re"] = "S",
                    ["mi"] = "D",
                    ["fa"] = "F",
                    ["so"] = "J",
                    ["la"] = "K",
                    ["ti"] = "L",
                };
            }
            root.Remove("KeyMapping");

            var sequence = new JArray();
            foreach (var ev in orderedEvents)
            {
                var lane = NormalizeLane(ev.Key);
                ev.Key = lane.ToString();

                bool isHold = ev.Kind == MusicNoteKind.Hold;

                var noteObj = _rawEventMap.TryGetValue(ev, out var raw)
                    ? (JObject)raw.DeepClone()
                    : new JObject();

                noteObj["time_ms"] = ev.TimeMs;
                noteObj["duration_ms"] = ev.DurationMs;
                noteObj["key"] = ev.Key;
                noteObj["action"] = isHold ? "hold" : "press";
                noteObj["type"] = isHold ? "hold" : "tap";

                noteObj["chord"] = string.IsNullOrWhiteSpace(ev.Chord)
                    ? KeyToChord(ev.Key)
                    : ev.Chord;

                if (!string.IsNullOrWhiteSpace(ev.Lyric))
                    noteObj["lyric"] = ev.Lyric;

                noteObj["time"] = ev.TimeMs;
                noteObj["duration"] = ev.DurationMs;

                noteObj.Remove("Time");
                noteObj.Remove("TimeMs");
                noteObj.Remove("Key");
                noteObj.Remove("Note");
                noteObj.Remove("Duration");
                noteObj.Remove("DurationMs");

                sequence.Add(noteObj);
            }

            root.Remove("Sequence");
            root["sequence"] = sequence;

            await File.WriteAllTextAsync(targetPath, root.ToString(Formatting.Indented));

            FilePathDisplay = targetPath;
            StatusMessage = "已保存";
            RequestClose?.Invoke(true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "保存曲谱失败");
            StatusMessage = "保存失败：" + ex.Message;
        }
    }

    private static void NormalizeEventsForParser(List<PerformanceEvent> orderedEvents)
    {
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        int idCounter = 0;

        var laneState = new Dictionary<MusicLane, (int LastStart, int MaxEnd, int MaxHoldEnd)>();

        for (int i = 0; i < orderedEvents.Count; i++)
        {
            var ev = orderedEvents[i];

            if (string.IsNullOrWhiteSpace(ev.NoteId) || !usedIds.Add(ev.NoteId))
            {
                string candidate;
                do
                {
                    candidate = $"note-{idCounter++}";
                } while (!usedIds.Add(candidate));
                ev.NoteId = candidate;
            }

            var lane = NormalizeLane(ev.Key);
            ev.Key = lane.ToString();
            ev.TimeMs = Math.Max(0, ev.TimeMs);
            ev.DurationMs = Math.Max(45, ev.DurationMs);

            bool hasPrior = laneState.TryGetValue(lane, out var prior);

            if (hasPrior && ev.TimeMs <= prior.LastStart)
            {
                int minStart = Math.Max(prior.LastStart + 1, ev.Kind == MusicNoteKind.Hold ? prior.MaxEnd : prior.MaxHoldEnd);
                ev.TimeMs = minStart;
            }

            if (ev.Kind == MusicNoteKind.Hold && hasPrior && ev.TimeMs < prior.MaxEnd)
            {
                int gap = prior.MaxEnd - ev.TimeMs;
                if (gap <= 120)
                {
                    ev.Kind = MusicNoteKind.Tap;
                    ev.DurationMs = Math.Clamp(ev.DurationMs, 45, 500);
                }
                else
                {
                    ev.TimeMs = prior.MaxEnd;
                }
            }

            if (ev.Kind == MusicNoteKind.Tap && hasPrior && ev.TimeMs < prior.MaxHoldEnd)
            {
                ev.TimeMs = prior.MaxHoldEnd;
            }

            long endLong = (long)ev.TimeMs + ev.DurationMs;
            if (endLong > int.MaxValue - 1000)
            {
                ev.DurationMs = Math.Max(45, int.MaxValue - 1000 - ev.TimeMs);
                endLong = (long)ev.TimeMs + ev.DurationMs;
            }

            int end = (int)endLong;
            int nextHoldEnd = ev.Kind == MusicNoteKind.Hold
                ? Math.Max(prior.MaxHoldEnd, end)
                : prior.MaxHoldEnd;
            int nextMaxEnd = Math.Max(prior.MaxEnd, end);

            laneState[lane] = (ev.TimeMs, nextMaxEnd, nextHoldEnd);
        }

        orderedEvents.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Title)) return "标题不能为空";
        if (string.IsNullOrWhiteSpace(Artist)) return "作者不能为空";
        if (SelectedInstrument == null || string.IsNullOrWhiteSpace(SelectedInstrument.Id)) return "请选择乐器";
        if (Bpm is < 30 or > 400) return "BPM 必须在 30–400 之间";
        if (Events.Count == 0) return "至少需要一个音符";

        foreach (var e in Events)
        {
            if (e.TimeMs < 0) return $"音符时间必须 >= 0（当前 {e.TimeMs}）";
            if (e.DurationMs <= 0) return $"音符时长必须 > 0（当前 {e.DurationMs}）";
            if (string.IsNullOrWhiteSpace(e.Key)) return "键位不能为空";
        }
        return null;
    }

    private static string MakeSafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(safe) ? "未命名曲谱" : safe;
    }

    // ============================================================
    // 简谱导入 / 导出
    // ============================================================

    [RelayCommand]
    private async Task ExportSimpleScoreAsync()
    {
        if (_disposed) return;
        if (Events.Count == 0)
        {
            StatusMessage = "没有可导出的音符";
            return;
        }

        try
        {
            var orderedEvents = Events.OrderBy(e => e.TimeMs).ToList();
            _timeline.Events = orderedEvents;
            _timeline.TotalDurationMs = orderedEvents.Max(e => e.TimeMs + Math.Max(45, e.DurationMs));

            _timeline.Metadata ??= new PetitSongMetadata();
            _timeline.Metadata.Title = Title;
            _timeline.Metadata.Artist = Artist;
            _timeline.Metadata.Bpm = Bpm;
            _timeline.Metadata.TimeSignature = TimeSignature;
            _timeline.Metadata.Instrument = SelectedInstrument?.Id ?? "recorder";
            _timeline.Metadata.Key = KeySignature;
            _timeline.Metadata.Version = Version;

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出简谱",
                Filter = "简谱文本 (*.txt)|*.txt|所有文件 (*.*)|*.*",
                DefaultExt = ".txt",
                FileName = MakeSafeFileName(Title) + ".txt",
            };
            if (dialog.ShowDialog() != true) return;

            string txtPath = dialog.FileName;
            string pngPath = Path.ChangeExtension(txtPath, ".png");

            string text = SimpleScoreService.ExportToText(_timeline, Bpm, TimeSignature);
            await File.WriteAllTextAsync(txtPath, text, System.Text.Encoding.UTF8);

            string status = $"已导出：{Path.GetFileName(txtPath)}";
            try
            {
                SimpleScoreService.ExportToImage(_timeline, Bpm, TimeSignature, pngPath);
                status += $" / {Path.GetFileName(pngPath)}";
            }
            catch (Exception pngEx)
            {
                Log.Warning(pngEx, "导出 PNG 失败");
                status += "（PNG 导出失败）";
            }

            StatusMessage = status;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "导出简谱失败");
            StatusMessage = "导出失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task ImportSimpleScoreAsync()
    {
        if (_disposed) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入简谱",
            Filter = "简谱文本 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            string text = await File.ReadAllTextAsync(dialog.FileName);

            if (Events.Count > 0)
            {
                var confirm = MessageBox.Show(
                    $"导入将覆盖当前 {Events.Count} 个音符，是否继续？",
                    "确认导入",
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.OK) return;
            }

            var parsed = SimpleScoreService.ImportFromText(text, Bpm, TimeSignature);
            if (parsed.Events.Count == 0)
            {
                StatusMessage = "导入失败：文件中未找到有效简谱（1~7 / - / 0 / |）";
                return;
            }

            if (!string.IsNullOrWhiteSpace(parsed.Title)) Title = parsed.Title;
            if (!string.IsNullOrWhiteSpace(parsed.Artist)) Artist = parsed.Artist;
            if (parsed.Bpm.HasValue) Bpm = parsed.Bpm.Value;
            if (!string.IsNullOrWhiteSpace(parsed.TimeSignature)) TimeSignature = parsed.TimeSignature;
            if (!string.IsNullOrWhiteSpace(parsed.Key)) KeySignature = parsed.Key;
            if (!string.IsNullOrWhiteSpace(parsed.Version)) Version = parsed.Version;
            if (!string.IsNullOrWhiteSpace(parsed.Instrument))
                SelectedInstrument = ResolveInstrumentOption(parsed.Instrument);

            StopPlayback();
            Events.Clear();
            _rawEventMap.Clear();
            _selectedEvents.Clear();

            foreach (var ev in parsed.Events) Events.Add(ev);

            ReplaceSelection(Events.Take(1));
            StatusMessage = $"已导入 {Events.Count} 个音符（来自 {Path.GetFileName(dialog.FileName)}）";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "导入简谱失败: {Path}", dialog.FileName);
            StatusMessage = "导入失败：" + ex.Message;
        }
    }

    // ============================================================
    // MIDI 导入
    // ============================================================

    [RelayCommand]
    private async Task ImportMidiAsync()
    {
        if (_disposed) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入 MIDI",
            Filter = "MIDI 文件 (*.mid;*.midi)|*.mid;*.midi|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            StatusMessage = "正在解析 MIDI…";

            var result = await Task.Run(() => MidiImportService.Import(dialog.FileName));

            if (result.Events.Count == 0)
            {
                StatusMessage = "MIDI 导入失败：" + (result.Warning ?? "没有有效音符");
                return;
            }

            if (Events.Count > 0)
            {
                var confirm = MessageBox.Show(
                    $"导入将覆盖当前 {Events.Count} 个音符，是否继续？\n\n"
                    + $"轨道：{result.TrackName}\n"
                    + $"移调：{result.BestShift:+#;-#;0} 半音\n"
                    + $"白键吸附：{result.SnappedCount} 个，折叠八度：{result.FoldedCount} 个\n"
                    + $"共提取 {result.TotalNotes} 个音符",
                    "确认导入 MIDI",
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.OK) return;
            }

            StopPlayback();
            Events.Clear();
            _rawEventMap.Clear();
            _selectedEvents.Clear();

            foreach (var ev in result.Events) Events.Add(ev);

            Bpm = result.Bpm;
            TimeSignature = result.TimeSignature;

            ReplaceSelection(Events.Take(1));
            StatusMessage = $"已导入 MIDI：{Path.GetFileName(dialog.FileName)}"
                + $" · 轨道 {result.TrackName}"
                + $" · 移调 {result.BestShift:+#;-#;0} 半音"
                + $" · 白键 {result.SnappedCount} / 折叠 {result.FoldedCount}"
                + $" · 共 {result.TotalNotes} 音";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "导入 MIDI 失败: {Path}", dialog.FileName);
            StatusMessage = "MIDI 导入失败：" + ex.Message;
        }
    }

    // ============================================================
    // 释放
    // ============================================================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsRecording) StopRecording();
        _synth.StopAllSustain();
        _playbackTimer.Stop();
        _synth.Dispose();
        RequestClose = null;
    }
}