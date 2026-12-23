using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.App.Windows;
using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Skins;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class InstrumentSkinPageViewModel(
    UILocalization text,
    AppLifetime lifetime,
    IConfigService config,
    InstrumentSkinRepository repository,
    InstrumentSkinPackageImporter importer,
    AutoInstrumentSessionCoordinator session,
    IGameWindowMonitor windowMonitor,
    MainWindowViewModel shell) : PageViewModel(text, lifetime)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource> _thumbnailCache =
        new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _skinLoadCts;

    [ObservableProperty] private IReadOnlyList<SkinGalleryItem> _allSkins = [];
    [ObservableProperty] private IReadOnlyList<SkinGalleryItem> _filteredSkins = [];
    [ObservableProperty] private SkinGalleryItem? _selectedSkin;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private InstrumentSkin _previewSkin = InstrumentSkin.Default;
    [ObservableProperty] private InstrumentRenderStyle _previewRenderStyle = InstrumentRenderStyle.Default;
    [ObservableProperty] private bool _isDemoPlaying = true;
    [ObservableProperty] private bool _isLoadingSkin;
    [ObservableProperty] private string _loadDiagnostic = "";
    [ObservableProperty] private bool _isOverlaySettingsTab;

    public bool IsVisualSettingsTab
    {
        get => !IsOverlaySettingsTab;
        set => IsOverlaySettingsTab = !value;
    }

    partial void OnIsOverlaySettingsTabChanged(bool value) =>
        OnPropertyChanged(nameof(IsVisualSettingsTab));

    private AutoInstrumentConfig InstrumentSettings => config.Config.AutoInstrument;
    private InstrumentOverlayEffectsConfig Effects => InstrumentSettings.Effects;

    public string OverlayText => session.OverlayFailure is not null
        ? Text.Get("AutoInstrument.Overlay.DeviceFailed")
        : session.SkinLoadCode is { } code
            ? Text.Get($"AutoInstrument.Skin.{code}")
            : OverlayEnabled
                ? (GPUOverlayEnabled ? Text.Get("UI.Instrument.Overlay.AccelerationReady") : Text.Get("UI.Instrument.Overlay.GPUDisabled"))
                : Text.Get("UI.Instrument.Overlay.Disabled");

    public bool OverlayEnabled
    {
        get => InstrumentSettings.OverlayEnabled;
        set => UpdateInstrumentConfig(c => c with { OverlayEnabled = value }, nameof(OverlayEnabled), nameof(OverlayText));
    }

    public bool GPUOverlayEnabled
    {
        get => InstrumentSettings.GPUOverlayEnabled;
        set => UpdateInstrumentConfig(c => c with { GPUOverlayEnabled = value }, nameof(GPUOverlayEnabled), nameof(OverlayText));
    }

    public double NoteTravelTimeMs
    {
        get => InstrumentSettings.NoteTravelTimeMs;
        set
        {
            if (UpdateInstrumentConfig(c => c with { NoteTravelTimeMs = Math.Clamp(value, 500, 8000) }, nameof(NoteTravelTimeMs)))
                RefreshRenderStyle();
        }
    }

    public int VisualOffsetMs
    {
        get => InstrumentSettings.VisualOffsetMs;
        set => UpdateInstrumentConfig(c => c with { VisualOffsetMs = Math.Clamp(value, -1000, 1000) }, nameof(VisualOffsetMs));
    }

    public string ActiveSkinId => config.Config.AutoInstrument.SkinId;

    public bool IsSelectedSkinEquipped => SelectedSkin is not null &&
        string.Equals(SelectedSkin.Info.Id, ActiveSkinId, StringComparison.OrdinalIgnoreCase);

    public string ApplyButtonText => IsSelectedSkinEquipped ? Text.Get("UI.Instrument.Skin.Equipped") : Text.Get("UI.Instrument.Skin.Apply");

    public bool CanApplySelectedSkin => SelectedSkin is not null && !IsSelectedSkinEquipped;

    public string DemoPlayButtonText => IsDemoPlaying ? Text.Get("UI.Instrument.Skin.PauseDemo") : Text.Get("UI.Instrument.Skin.PlayDemo");

    public Wpf.Ui.Controls.SymbolRegular DemoPlaySymbol => IsDemoPlaying
        ? Wpf.Ui.Controls.SymbolRegular.Pause24
        : Wpf.Ui.Controls.SymbolRegular.Play24;

    // --- 皮肤视觉与光效配置（归属皮肤界面，实时生效于预览与悬浮谱面） ---
    public bool ShowBackgroundDeco
    {
        get => Effects.ShowBackgroundDeco;
        set => UpdateEffects(e => e with { ShowBackgroundDeco = value }, nameof(ShowBackgroundDeco));
    }

    public double BackgroundOpacity
    {
        get => Effects.BackgroundOpacity;
        set => UpdateEffects(e => e with { BackgroundOpacity = Math.Clamp(value, 0.0, 1.0) }, nameof(BackgroundOpacity));
    }

    public double EffectIntensity
    {
        get => Effects.Intensity;
        set => UpdateEffects(e => e with { Intensity = Math.Clamp(value, 0.1, 1.0) }, nameof(EffectIntensity));
    }

    public bool ShowKeyLabels
    {
        get => Effects.ShowKeyLabels;
        set => UpdateEffects(e => e with { ShowKeyLabels = value }, nameof(ShowKeyLabels));
    }

    public bool SyncLines
    {
        get => Effects.SyncLines;
        set => UpdateEffects(e => e with { SyncLines = value }, nameof(SyncLines));
    }

    public bool HoldGlow
    {
        get => Effects.HoldGlow;
        set => UpdateEffects(e => e with { HoldGlow = value }, nameof(HoldGlow));
    }

    public bool HitBursts
    {
        get => Effects.HitBursts;
        set => UpdateEffects(e => e with { HitBursts = value }, nameof(HitBursts));
    }

    public bool LaneGuides
    {
        get => Effects.LaneGuides;
        set => UpdateEffects(e => e with { LaneGuides = value }, nameof(LaneGuides));
    }

    public string SkinCountText => Text.Get("UI.Instrument.Skin.Count", ("visible", FilteredSkins.Count), ("total", AllSkins.Count));

    public event EventHandler? DemoResetRequested;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnIsDemoPlayingChanged(bool value) =>
        OnPropertiesChanged(nameof(DemoPlayButtonText), nameof(DemoPlaySymbol));

    partial void OnSelectedSkinChanged(SkinGalleryItem? value)
    {
        OnPropertiesChanged(
            nameof(IsSelectedSkinEquipped),
            nameof(ApplyButtonText),
            nameof(CanApplySelectedSkin));
        if (value is not null)
            _ = LoadPreviewSkinAsync(value.Info.Id);
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(SkinCountText), nameof(ApplyButtonText), nameof(DemoPlayButtonText), nameof(OverlayText));
    }

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        RefreshRenderStyle();
        await LoadSkinsAsync(token);
    }

    protected override void OnLeave()
    {
        CancelSkinLoad();
        base.OnLeave();
    }

    private void RefreshRenderStyle()
    {
        var appConfig = config.Config;
        PreviewRenderStyle = InstrumentRenderStyle.FromConfig(appConfig.AutoInstrument, appConfig.GameKeys) with
        {
            Layout = new InstrumentOverlayLayoutConfig { JudgementLine = .78 },
            VisualOffsetMs = 0
        };
        OnPropertiesChanged(
            nameof(ShowBackgroundDeco), nameof(BackgroundOpacity), nameof(EffectIntensity),
            nameof(ShowKeyLabels), nameof(SyncLines), nameof(HoldGlow), nameof(HitBursts), nameof(LaneGuides),
            nameof(OverlayEnabled), nameof(GPUOverlayEnabled), nameof(OverlayText),
            nameof(NoteTravelTimeMs), nameof(VisualOffsetMs));
    }

    private bool UpdateInstrumentConfig(Func<AutoInstrumentConfig, AutoInstrumentConfig> edit, params string[] properties)
    {
        if (!TryChange(() => config.Update(current => current with { AutoInstrument = edit(current.AutoInstrument) })))
            return false;
        OnPropertiesChanged(properties);
        return true;
    }

    private void UpdateEffects(Func<InstrumentOverlayEffectsConfig, InstrumentOverlayEffectsConfig> edit, string property)
    {
        if (TryChange(() => config.Update(current => current with
        {
            AutoInstrument = current.AutoInstrument with
            {
                Effects = edit(current.AutoInstrument.Effects)
            }
        })))
        {
            OnPropertyChanged(property);
            RefreshRenderStyle();
        }
    }

    [RelayCommand]
    private void ResetVisualDefaults()
    {
        if (TryChange(() => config.Update(current => current with
        {
            AutoInstrument = current.AutoInstrument with
            {
                Effects = new InstrumentOverlayEffectsConfig()
            }
        })))
        {
            RefreshRenderStyle();
            SetStatus("UI.Instrument.VisualReset");
        }
    }

    [RelayCommand]
    private void ResetLayout()
    {
        if (UpdateInstrumentConfig(c => c with { Layout = new InstrumentOverlayLayoutConfig() }))
            SetStatus("UI.Instrument.LayoutReset");
    }

    [RelayCommand]
    private void OpenLayoutAdjuster()
    {
        var original = InstrumentSettings.Layout;
        var adjuster = new InstrumentLayoutAdjustWindow(Text, original, windowMonitor.GetSnapshot(), previewLayout =>
        {
            TryChange(() => config.Update(current => current with
            {
                AutoInstrument = current.AutoInstrument with { Layout = previewLayout }
            }));
        });

        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            adjuster.Owner = owner;

        bool? saved = adjuster.ShowDialog();
        if (saved == true)
        {
            UpdateInstrumentConfig(c => c with { Layout = adjuster.ResultLayout });
            SetStatus("UI.Instrument.LayoutSaved");
        }
        else
        {
            UpdateInstrumentConfig(c => c with { Layout = original });
        }
    }

    private async Task LoadSkinsAsync(CancellationToken token)
    {
        var infos = await Task.Run(() =>
        {
            var skins = repository.Browse();
            var result = new List<(InstrumentSkinInfo Info, ImageSource? Thumbnail)>(skins.Count);
            foreach (var skin in skins)
            {
                token.ThrowIfCancellationRequested();
                result.Add((skin, GetOrCreateThumbnail(skin)));
            }
            return result;
        }, token);
        token.ThrowIfCancellationRequested();

        string activeId = ActiveSkinId;
        string? prevSelectedId = SelectedSkin?.Info.Id;

        var items = infos.Select(entry =>
        {
            var (info, thumb) = entry;
            bool equipped = string.Equals(info.Id, activeId, StringComparison.OrdinalIgnoreCase);
            return new SkinGalleryItem(info, Text, thumb, equipped);
        }).ToArray();

        AllSkins = items;
        ApplyFilter(preferredId: prevSelectedId ?? activeId);
    }

    private void ApplyFilter(string? preferredId = null)
    {
        string query = SearchText.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? AllSkins
            : AllSkins.Where(item =>
                item.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Info.DisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                item.Info.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        FilteredSkins = filtered;
        OnPropertyChanged(nameof(SkinCountText));

        string? targetId = preferredId ?? SelectedSkin?.Info.Id ?? ActiveSkinId;
        var next = filtered.FirstOrDefault(s => string.Equals(s.Info.Id, targetId, StringComparison.OrdinalIgnoreCase))
                   ?? filtered.FirstOrDefault();
        if (!ReferenceEquals(SelectedSkin, next))
            SelectedSkin = next;
        else if (next is not null)
            _ = LoadPreviewSkinAsync(next.Info.Id);
    }

    private async Task LoadPreviewSkinAsync(string skinId)
    {
        CancelSkinLoad();
        var cts = new CancellationTokenSource();
        _skinLoadCts = cts;
        IsLoadingSkin = true;
        LoadDiagnostic = "";
        try
        {
            var token = cts.Token;
            var result = await Task.Run(() => repository.Load(skinId, token), token);
            if (cts.IsCancellationRequested)
                return;
            PreviewSkin = result.Skin;
            LoadDiagnostic = result.Code == InstrumentSkinLoadCode.Loaded
                ? ""
                : Text.Get(result.LocalizationKey);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("SkinPreviewLoadFailed ErrorType={0}", error.GetType().Name);
            if (!cts.IsCancellationRequested)
                LoadDiagnostic = Text.Get("AutoInstrument.Skin.AssetUnavailable");
        }
        finally
        {
            if (ReferenceEquals(_skinLoadCts, cts))
                IsLoadingSkin = false;
        }
    }

    private void CancelSkinLoad()
    {
        var existing = Interlocked.Exchange(ref _skinLoadCts, null);
        if (existing is not null)
        {
            existing.Cancel();
            existing.Dispose();
        }
    }

    [RelayCommand]
    private void ApplySelectedSkin()
    {
        if (SelectedSkin is not { } item)
            return;

        if (!TryChange(() => config.Update(current => current with
        {
            AutoInstrument = current.AutoInstrument with { SkinId = item.Info.Id }
        })))
            return;

        foreach (var skin in AllSkins)
            skin.IsEquipped = string.Equals(skin.Info.Id, item.Info.Id, StringComparison.OrdinalIgnoreCase);

        OnPropertiesChanged(nameof(ActiveSkinId), nameof(IsSelectedSkinEquipped), nameof(ApplyButtonText), nameof(CanApplySelectedSkin));
        SetStatus("UI.Instrument.SkinApplied", ("name", item.DisplayTitle));
    }

    [RelayCommand]
    private void ToggleDemoPlayback() => IsDemoPlaying = !IsDemoPlaying;

    [RelayCommand]
    private void ResetDemo() => DemoResetRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private Task RefreshSkinsAsync(CancellationToken token) =>
        RunAsync(LoadSkinsAsync, "UI.Instrument.LibraryFailed", token);

    [RelayCommand]
    private async Task ImportSkinPackageAsync(CancellationToken token)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Text.Get("UI.Instrument.Skin.ImportDialogTitle"),
            Filter = Text.Get("UI.Instrument.Skin.ImportDialogFilter"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        await ImportSkinArchiveAsync(dialog.FileName, token);
    }

    internal async Task<bool> ImportSkinArchiveAsync(string archivePath, CancellationToken token = default)
    {
        try
        {
            var imported = await Task.Run(() => importer.ImportAsync(archivePath, token), token);
            await LoadSkinsAsync(token);
            ApplyFilter(preferredId: imported.Id);
            SetStatus("UI.Instrument.Skin.ImportSuccess", ("name", imported.DisplayName));
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (InvalidOperationException ex) when (ex.Message == "AutoInstrument.Skin.AlreadyInstalled")
        {
            SetStatus("UI.Instrument.Skin.ImportAlreadyInstalled");
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            System.Diagnostics.Trace.TraceWarning("SkinPackageImportFailed ErrorType={0} Message={1}", ex.GetType().Name, ex.Message);
            SetStatus("UI.Instrument.Skin.ImportFailed");
            return false;
        }
    }

    [RelayCommand]
    private void OpenSkinsDirectory() => TryChange(() =>
    {
        Directory.CreateDirectory(repository.SkinsDirectory);
        ShellLinks.OpenFolder(repository.SkinsDirectory);
    });

    [RelayCommand]
    private void BackToAutoInstrument() => shell.RequestNavigate("AutoInstrument");

    private ImageSource? GetOrCreateThumbnail(InstrumentSkinInfo info)
    {
        string key = info.PreviewImagePath ?? $"vec:{info.Id}:{info.Backdrop:X6}:{info.AccentPrimary:X6}:{info.AccentSecondary:X6}";
        if (_thumbnailCache.TryGetValue(key, out var cached))
            return cached;

        var image = LoadImageFile(info.PreviewImagePath, decodeWidth: 360) ?? CreateStylizedThumbnail(info);
        _thumbnailCache[key] = image;
        return image;
    }

    private static ImageSource? LoadImageFile(string? path, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0)
                bmp.DecodePixelWidth = decodeWidth;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Trace.TraceWarning("SkinPreviewDecodeFailed ErrorType={0}", error.GetType().Name);
            return null;
        }
    }

    public static ImageSource CreateStylizedThumbnail(InstrumentSkinInfo info)
    {
        var backdrop = ColorFromRGB(info.Backdrop);
        var primary = ColorFromRGB(info.AccentPrimary);
        var secondary = ColorFromRGB(info.AccentSecondary);

        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb((byte)Math.Max(0, backdrop.R * 0.7), (byte)Math.Max(0, backdrop.G * 0.7), (byte)Math.Max(0, backdrop.B * 0.7)),
                Color.FromRgb((byte)Math.Min(255, backdrop.R + primary.R / 5), (byte)Math.Min(255, backdrop.G + primary.G / 5), (byte)Math.Min(255, backdrop.B + primary.B / 5)),
                new Point(0, 0), new Point(0, 1));
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, 240, 110));

            var guidePen = new Pen(new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)), 1.0);
            guidePen.Freeze();
            for (int i = 0; i < 7; i++)
            {
                double x = 36 + i * 28;
                dc.DrawLine(guidePen, new Point(x, 12), new Point(x, 86));
            }

            var strikePen = new Pen(new SolidColorBrush(Color.FromArgb(200, secondary.R, secondary.G, secondary.B)), 2.0);
            strikePen.Freeze();
            dc.DrawLine(strikePen, new Point(22, 86), new Point(218, 86));

            var holdBrush = new SolidColorBrush(Color.FromArgb(165, primary.R, primary.G, primary.B));
            holdBrush.Freeze();
            dc.DrawRoundedRectangle(holdBrush, null, new Rect(58, 22, 12, 64), 4, 4);
            dc.DrawRoundedRectangle(holdBrush, null, new Rect(170, 32, 12, 54), 4, 4);

            var primaryBrush = new SolidColorBrush(primary);
            var secondaryBrush = new SolidColorBrush(secondary);
            primaryBrush.Freeze();
            secondaryBrush.Freeze();
            dc.DrawEllipse(primaryBrush, null, new Point(64, 86), 8, 8);
            dc.DrawEllipse(secondaryBrush, null, new Point(120, 52), 8, 8);
            dc.DrawEllipse(secondaryBrush, null, new Point(148, 36), 8, 8);
            dc.DrawEllipse(primaryBrush, null, new Point(176, 86), 8, 8);
        }

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private static Color ColorFromRGB(uint rgb) =>
        Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    internal static string GetDisplayTitle(InstrumentSkinInfo info, UILocalization text)
    {
        if (info.DisplayName is not { Length: > 0 } name)
            return info.IsBuiltIn ? text.Get("AutoInstrument.Skin.Default") : info.Id;

        if (!info.IsBuiltIn)
            return name;

        const string builtInPrefix = "builtin:";
        if (info.Id.StartsWith(builtInPrefix, StringComparison.OrdinalIgnoreCase))
            return text.GetIfDefault($"UI.Instrument.Skin.Builtin.{info.Id[builtInPrefix.Length..]}", name);

        return info.Id == InstrumentSkin.DefaultId ? text.GetIfDefault("UI.Instrument.Skin.BuiltinTitle", name) : name;
    }

    public sealed partial class SkinGalleryItem : ObservableObject
    {
        private readonly UILocalization _text;

        public SkinGalleryItem(InstrumentSkinInfo info, UILocalization text, ImageSource? thumbnail, bool isEquipped)
        {
            Info = info;
            _text = text;
            Thumbnail = thumbnail;
            _isEquipped = isEquipped;
            System.Windows.WeakEventManager<UILocalization, EventArgs>.AddHandler(
                text, nameof(UILocalization.Changed), OnLocaleChanged);
        }

        private void OnLocaleChanged(object? sender, EventArgs e)
        {
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(Description));
        }

        public InstrumentSkinInfo Info { get; }
        public ImageSource? Thumbnail { get; }

        [ObservableProperty]
        private bool _isEquipped;

        public string DisplayTitle => GetDisplayTitle(Info, _text);

        public string Description => Info.DescriptionLocalizationKey is { } key
            ? _text.Get(key, ("author", Info.Author))
            : Info.Description ?? _text.Get("AutoInstrument.Skin.CustomDescription");
    }
}
