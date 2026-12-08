using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.ViewModel.Windows;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.View.Windows;

public partial class MidiEditorWindow : FluentWindow
{
    private readonly MidiEditorViewModel _viewModel;
    private readonly CancellationTokenSource _loadCts = new();
    private bool _isShownAsDialog;

    // ★ 虚拟键盘：鼠标同时只允许按住一个键，切换时自动释放前一个
    private MusicLane? _virtualKeyActive;

    public MidiEditorWindow(
    string? filePath,
    string? songsDirectory,
    Func<string?, string?, CancellationToken, Task<ExternalScoreLoadResult>>? loadScoreAsync = null)
    {
        InitializeComponent();

        _viewModel = new MidiEditorViewModel(filePath, songsDirectory, loadScoreAsync);
        _viewModel.RequestClose += OnRequestClose;
        DataContext = _viewModel;

        PianoRoll.LaneAuditionRequested += OnLaneAuditionRequested;
        PianoRoll.SeekRequested += OnSeekRequested;
        PianoRoll.SelectionChanged += OnSelectionChanged;

        PreviewKeyDown += OnRecordPreviewKeyDown;
        PreviewKeyUp += OnRecordPreviewKeyUp;

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    public MidiEditorWindow(
        string? filePath,
        string? songsDirectory,
        Func<string?, string, CancellationToken, Task<IReadOnlyList<PerformanceTimeline>>>? scanScoresAsync = null)
    {
        InitializeComponent();

        Func<string?, string?, CancellationToken, Task<ExternalScoreLoadResult>>? loadScoreAsync =
            scanScoresAsync == null
                ? null
                : async (targetFile, targetDir, ct) =>
                {
                    if (string.IsNullOrWhiteSpace(targetFile) || !File.Exists(targetFile))
                        return new ExternalScoreLoadResult(null);

                    try
                    {
                        var scores = await scanScoresAsync(targetDir ?? string.Empty, "全部乐器", ct);
                        var matched = scores.FirstOrDefault(s =>
                            string.Equals(
                                Path.GetFullPath(s.FilePath),
                                Path.GetFullPath(targetFile),
                                StringComparison.OrdinalIgnoreCase));

                        return new ExternalScoreLoadResult(matched);
                    }
                    catch (InvalidDataException ex)
                    {
                        var rawJson = await File.ReadAllTextAsync(targetFile, ct);
                        return new ExternalScoreLoadResult(null, rawJson, ex.Message);
                    }
                };

        _viewModel = new MidiEditorViewModel(filePath, songsDirectory, loadScoreAsync);
        _viewModel.RequestClose += OnRequestClose;
        DataContext = _viewModel;

        PianoRoll.LaneAuditionRequested += OnLaneAuditionRequested;
        PianoRoll.SeekRequested += OnSeekRequested;
        PianoRoll.SelectionChanged += OnSelectionChanged;

        PreviewKeyDown += OnRecordPreviewKeyDown;
        PreviewKeyUp += OnRecordPreviewKeyUp;

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    public new bool? ShowDialog()
    {
        _isShownAsDialog = true;
        return base.ShowDialog();
    }

    public new void Show()
    {
        _isShownAsDialog = false;
        base.Show();
    }

    private void OnLaneAuditionRequested(MusicLane lane, int durMs)
        => _viewModel.AuditionLane(lane, durMs);

    private void OnSeekRequested(double ms)
        => _viewModel.SeekTo(ms);

    private void OnSelectionChanged()
        => _viewModel.NotifySelectionChanged();

    // ============================================================
    // 键盘录制转发（走 BeginNotePress / EndNotePress）
    // ============================================================

    private void OnRecordPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MidiEditorViewModel vm) return;
        if (!vm.IsRecording) return;
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (Keyboard.FocusedElement is TextBoxBase) return;
        if (e.Handled) return;

        if (TryMapRecordKey(e.Key, out var lane))
        {
            vm.BeginNotePress(lane);
            e.Handled = true;
        }
    }

    private void OnRecordPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (DataContext is not MidiEditorViewModel vm) return;
        if (!vm.IsRecording) return;
        if (Keyboard.FocusedElement is TextBoxBase) return;

        if (TryMapRecordKey(e.Key, out var lane))
        {
            vm.EndNotePress(lane);
            e.Handled = true;
        }
    }

    private static bool TryMapRecordKey(Key key, out MusicLane lane)
    {
        switch (key)
        {
            case Key.A: lane = MusicLane.A; return true;
            case Key.S: lane = MusicLane.S; return true;
            case Key.D: lane = MusicLane.D; return true;
            case Key.F: lane = MusicLane.F; return true;
            case Key.J: lane = MusicLane.J; return true;
            case Key.K: lane = MusicLane.K; return true;
            case Key.L: lane = MusicLane.L; return true;
            default: lane = default; return false;
        }
    }

    // ============================================================
    // ★ 虚拟键盘：鼠标按压
    // ============================================================

    private void OnVirtualKeyDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.Tag is not string tag || !Enum.TryParse<MusicLane>(tag, out var lane)) return;

        // 单鼠标只能按住一个键：切换时释放前一个
        if (_virtualKeyActive.HasValue && _virtualKeyActive.Value != lane)
        {
            _viewModel.EndNotePress(_virtualKeyActive.Value);
        }

        _virtualKeyActive = lane;

        // 捕获鼠标：用户按住后拖出按钮区域，仍然能收到 MouseUp
        fe.CaptureMouse();

        _viewModel.BeginNotePress(lane);
        e.Handled = true;
    }

    private void OnVirtualKeyUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.Tag is not string tag || !Enum.TryParse<MusicLane>(tag, out var lane)) return;

        if (_virtualKeyActive == lane)
        {
            _viewModel.EndNotePress(lane);
            _virtualKeyActive = null;
        }

        if (fe.IsMouseCaptured) fe.ReleaseMouseCapture();
        e.Handled = true;
    }

    // ============================================================
    // 生命周期
    // ============================================================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.InitializeAsync(_loadCts.Token);
            if (!_loadCts.IsCancellationRequested)
            {
                PianoRoll.InvalidateVisual();
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭取消加载
        }
        catch (Exception ex)
        {
            _viewModel.StatusMessage = "初始化失败：" + ex.Message;
        }
    }

    private void OnNotePropertyChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedEvent != null)
        {
            _viewModel.SelectedEvent.Kind = _viewModel.SelectedEvent.DurationMs > 200
                ? MusicNoteKind.Hold
                : MusicNoteKind.Tap;
        }
        PianoRoll.InvalidateVisual();
    }

    private void OnRequestClose(bool saveResult)
    {
        SetDialogResultSafe(saveResult);
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        SetDialogResultSafe(false);
        Close();
    }

    private void SetDialogResultSafe(bool result)
    {
        if (_isShownAsDialog && IsLoaded)
        {
            DialogResult = result;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Loaded -= OnLoaded;
        Closed -= OnClosed;

        PreviewKeyDown -= OnRecordPreviewKeyDown;
        PreviewKeyUp -= OnRecordPreviewKeyUp;

        // ★ 若鼠标正在按住虚拟键时关闭窗口，先释放 voice
        if (_virtualKeyActive.HasValue)
        {
            _viewModel.EndNotePress(_virtualKeyActive.Value);
            _virtualKeyActive = null;
        }
        _viewModel.StopAllSustain();   // 需在 VM 上加这个转发方法（见下）

        _loadCts.Cancel();
        _loadCts.Dispose();

        PianoRoll.LaneAuditionRequested -= OnLaneAuditionRequested;
        PianoRoll.SeekRequested -= OnSeekRequested;
        PianoRoll.SelectionChanged -= OnSelectionChanged;

        _viewModel.RequestClose -= OnRequestClose;
        _viewModel.StopPlaybackCommand.Execute(null);
        _viewModel.Dispose();
    }
}