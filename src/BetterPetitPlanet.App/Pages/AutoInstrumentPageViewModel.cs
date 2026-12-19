using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.AutoInstrument.Skins;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class AutoInstrumentPageViewModel(
    UILocalization text,
    AppLifetime lifetime,
    ICaptureHub capture,
    IConfigService config,
    AutoInstrumentTimelineControl timeline,
    AutoInstrumentSessionCoordinator session,
    AutoInstrumentLibraryService library,
    InstrumentSkinRepository skins,
    InstrumentSkinPackageImporter importer,
    InstrumentDetector detector,
    IGameWindowMonitor windowMonitor,
    MainWindowViewModel shell) : PreviewPageViewModel(text, lifetime, capture)
{
    private AutoInstrumentSessionSnapshot _snapshot = timeline.Snapshot;
    private InstrumentDetection? _detection;
    private PerformanceTimeline? _playingScore;
    private bool _seeking;
    private bool _handlingCompletion;
    private Guid _completedSessionHandled;

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedFormat = "all";
    [ObservableProperty] private string _selectedInstrument = "all";
    [ObservableProperty] private IReadOnlyList<PerformanceTimeline> _visibleScores = [];
    [ObservableProperty] private IReadOnlyList<PerformanceTimeline> _scores = [];
    [ObservableProperty] private IReadOnlyList<InstrumentSkinInfo> _availableSkins = [];
    [ObservableProperty] private PerformanceTimeline? _selectedScore;
    [ObservableProperty] private double _seekSeconds;
    [ObservableProperty] private ImageSource? _currentSkinThumbnail;
    [ObservableProperty] private string _currentSkinTitle = text.Get("UI.Instrument.Skin.BuiltinTitle");
    [ObservableProperty] private string _currentSkinSubtitle = text.Get("UI.Instrument.Skin.BuiltinTheme");

    public string PlaybackStatus => Text.Get(_snapshot.LocalizationKey);

    public string DetectorStatus => Text.Get("UI.Instrument.DetectorStatus",
        ("state", Text.Get($"UI.Instrument.Detector.{_detection?.Code ??
            (_snapshot.InstrumentId is null ? InstrumentDetectionCode.Absent : InstrumentDetectionCode.Confirmed)}")),
        ("instrument", (_snapshot.InstrumentId ?? _detection?.InstrumentId) is { } id
            ? Text.Get(AutoInstrumentLibraryService.GetInstrumentLocalizationKey(id)
                ?? $"AutoInstrument.Instrument.{char.ToUpperInvariant(id[0]) + id[1..]}")
            : Text.Get("UI.Unavailable")));

    public string SongsDirectory => library.LibraryDirectory;
    public string MusicFolderDisplayText => SongsDirectory;
    public string SongCountText => Text.Get("UI.Instrument.Library.Count", ("visible", VisibleScores.Count), ("total", Scores.Count));
    public IReadOnlyList<LocalizedChoice<string>> AvailableFormats { get; } =
    [
        text.Choice("all", "UI.Instrument.Library.AllFormats"),
        text.Choice("JSON", "UI.Instrument.Library.JSONFormat"),
        text.Choice("MIDI", "UI.Instrument.Library.MIDIFormat"),
        text.Choice("other", "UI.Instrument.Library.OtherFormat")
    ];
    public IReadOnlyList<LocalizedChoice<string>> AvailableInstruments { get; } =
    [
        text.Choice("all", "UI.Instrument.Library.AllInstruments"),
        text.Choice("guitar", "AutoInstrument.Instrument.Guitar"),
        text.Choice("recorder", "AutoInstrument.Instrument.Recorder")
    ];
    public string CurrentSongTitle => (_playingScore ?? SelectedScore)?.Metadata.Title ?? Text.Get("UI.Instrument.Library.SelectScore");
    public string CurrentTimeText => TimeSpan.FromSeconds(SeekSeconds).ToString(@"mm\:ss", Text.Culture);
    public string TotalTimeText => TimeSpan.FromMilliseconds(DurationMs).ToString(@"mm\:ss", Text.Culture);
    public IReadOnlyList<SongSectionMarker> SectionMarkers => (_playingScore ?? SelectedScore)?.Sections ?? [];
    public SymbolRegular PlayPauseSymbol => IsPlaying || IsPreparing ? SymbolRegular.Pause24 : SymbolRegular.Play24;
    private double DurationMs => IsActive ? _snapshot.DurationMs : SelectedScore?.TotalDurationMs ?? 0;
    public double DurationSeconds => Math.Max(1, DurationMs / 1000);
    public bool IsPlaying => _snapshot.Phase == AutoInstrumentPlaybackPhase.Playing;
    public bool IsPreparing => _snapshot.Phase == AutoInstrumentPlaybackPhase.Preparing;
    public bool IsActive => IsPlaying || IsPreparing || _snapshot.Phase == AutoInstrumentPlaybackPhase.Paused;
    public bool CanSeek => IsActive && !IsPreparing;

    partial void OnSelectedScoreChanged(PerformanceTimeline? value)
    {
        if (!IsActive)
            SeekSeconds = 0;
        NotifyCurrentScore();
    }

    partial void OnSearchTextChanged(string value) => ApplyLibraryFilters();
    partial void OnSelectedFormatChanged(string value) => ApplyLibraryFilters();
    partial void OnSelectedInstrumentChanged(string value) => ApplyLibraryFilters();
    partial void OnSeekSecondsChanged(double value) => OnPropertyChanged(nameof(CurrentTimeText));

    private void ApplyLibraryFilters()
    {
        string query = SearchText.Trim();
        VisibleScores = Scores.Where(score =>
            (SelectedFormat == "all" || SelectedFormat == (score.SourceFormat switch
            {
                ScoreSourceFormat.MIDI => "MIDI",
                ScoreSourceFormat.PetitJSON => "JSON",
                _ => "other"
            })) &&
            (SelectedInstrument == "all" || SelectedInstrument == score.Metadata.Instrument) &&
            (score.Metadata.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             score.Metadata.Artist.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             (score.FilePath?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))).ToArray();
        OnPropertyChanged(nameof(SongCountText));
        if (!VisibleScores.Contains(SelectedScore))
            SelectedScore = VisibleScores.FirstOrDefault();
    }

    private void NotifyCurrentScore() =>
        OnPropertiesChanged(nameof(CurrentSongTitle), nameof(DurationSeconds), nameof(TotalTimeText), nameof(SectionMarkers));

    protected override Task OnVisitAsync(CancellationToken token)
    {
        NotifyAllConfigProperties();
        return Task.WhenAll(base.OnVisitAsync(token), ProbeAsync(token), LoadLibraryAsync(token));
    }

    protected override void OnLeave()
    {
        _seeking = false;
        base.OnLeave();
    }

    private async Task ProbeAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(380));
        long sequence = 0;
        do
        {
            if (!IsActive && Capture.State.Status == CaptureStatus.Capturing)
            {
                var observed = await Task.Run(() => detector.Detect(windowMonitor.GetSnapshot(), sequence), token);
                token.ThrowIfCancellationRequested();
                if (observed is not null)
                {
                    sequence = observed.Frame.FrameSeq;
                    _detection = observed;
                }
            }
            else
                _detection = null;
            OnPropertyChanged(nameof(DetectorStatus));
        }
        while (await timer.WaitForNextTickAsync(token));
    }

    private async Task LoadLibraryAsync(CancellationToken token)
    {
        var found = await library.ScanAsync(cancellationToken: token);
        token.ThrowIfCancellationRequested();
        string? selection = SelectedScore?.FilePath;
        Scores = found;
        SelectedScore = found.FirstOrDefault(score => score.FilePath == selection);
        ApplyLibraryFilters();
        OnPropertiesChanged(nameof(SongsDirectory), nameof(MusicFolderDisplayText));
        await LoadSkinsSummaryAsync(token);
    }

    private async Task LoadSkinsSummaryAsync(CancellationToken token)
    {
        var found = await Task.Run(skins.Browse, token);
        token.ThrowIfCancellationRequested();
        AvailableSkins = found;
        RefreshCurrentSkinSummary();
    }

    private void RefreshCurrentSkinSummary()
    {
        string skinId = Settings.SkinId;
        var active = AvailableSkins.FirstOrDefault(s => string.Equals(s.Id, skinId, StringComparison.OrdinalIgnoreCase))
                     ?? AvailableSkins.FirstOrDefault();
        if (active is null)
        {
            CurrentSkinTitle = Text.Get("AutoInstrument.Skin.Default");
            CurrentSkinSubtitle = Text.Get("UI.Instrument.Skin.DefaultTheme");
            CurrentSkinThumbnail = null;
            return;
        }

        CurrentSkinTitle = InstrumentSkinPageViewModel.GetDisplayTitle(active, Text);
        CurrentSkinSubtitle = active.IsBuiltIn ? Text.Get("UI.Instrument.Skin.CurrentTheme") : Text.Get("UI.Instrument.Skin.CustomTheme");

        CurrentSkinThumbnail = LoadSkinThumb(active);
    }

    private static ImageSource LoadSkinThumb(InstrumentSkinInfo info)
    {
        if (!string.IsNullOrWhiteSpace(info.PreviewImagePath) && File.Exists(info.PreviewImagePath))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 220;
                bmp.UriSource = new Uri(info.PreviewImagePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                // Fallback to stylized vector preview.
            }
        }
        return InstrumentSkinPageViewModel.CreateStylizedThumbnail(info);
    }

    private const string OnlineFluteStudioURL = "https://petit-flute.hodaru.com/";

    [RelayCommand]
    private void OpenFluteStudio() => ShellLinks.OpenURL(OnlineFluteStudioURL);

    [RelayCommand]
    private void OpenSkinGallery() => shell.RequestNavigate("InstrumentSkins");

    [RelayCommand]
    private Task ReloadLibraryAsync(CancellationToken token) =>
        RunAsync(LoadLibraryAsync, "UI.Instrument.LibraryFailed", token);

    [RelayCommand]
    private Task SelectLibraryDirectoryAsync(CancellationToken token)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Text.Get("UI.Instrument.Library.ChooseDialog"),
            InitialDirectory = Directory.Exists(SongsDirectory) ? SongsDirectory : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return Task.CompletedTask;

        if (!SetInstrumentConfig(c => c with { ScoreDirectory = dialog.FolderName }, nameof(SongsDirectory), nameof(MusicFolderDisplayText)))
            return Task.CompletedTask;

        return ReloadLibraryAsync(token);
    }

    [RelayCommand]
    private Task ResetLibraryDirectoryAsync(CancellationToken token)
    {
        if (!SetInstrumentConfig(c => c with { ScoreDirectory = "songs" }, nameof(SongsDirectory), nameof(MusicFolderDisplayText)))
            return Task.CompletedTask;
        SetStatus("UI.Instrument.LibraryReset");
        return ReloadLibraryAsync(token);
    }

    [RelayCommand]
    private void OpenLibrary() => TryChange(() =>
    {
        Directory.CreateDirectory(library.LibraryDirectory);
        ShellLinks.OpenFolder(library.LibraryDirectory);
    });

    [RelayCommand]
    private Task ImportSkinAsync(CancellationToken token)
    {
        var dialog = new OpenFileDialog { Filter = Text.Get("UI.Instrument.SkinFilter"), CheckFileExists = true };
        return dialog.ShowDialog() == true ? RunAsync(async stop =>
        {
            var imported = await importer.ImportAsync(dialog.FileName, stop);
            SetInstrumentConfig(current => current with { SkinId = imported.Id });
            await LoadSkinsSummaryAsync(stop);
            SetStatus(imported.HasCleanupFailure ? "UI.Instrument.SkinImportedCleanup" : "UI.Instrument.SkinImported");
        }, "UI.Instrument.SkinImportFailed", token) : Task.CompletedTask;
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(PlaybackStatus), nameof(DetectorStatus), nameof(PlayPauseSymbol),
            nameof(OverlayText), nameof(IsPlaying), nameof(IsPreparing), nameof(IsActive), nameof(CanSeek),
            nameof(SongCountText), nameof(InputModeDisplayText), nameof(PlaybackModeToolTip));
        NotifyCurrentScore();
        RefreshCurrentSkinSummary();
    }
}
