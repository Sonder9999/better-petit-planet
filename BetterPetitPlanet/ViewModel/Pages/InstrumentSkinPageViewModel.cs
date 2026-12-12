using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.GameTask.Music.Skins;
using BetterPetitPlanet.View.Controls.Music;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.ViewModel.Pages;

public sealed partial class InstrumentSkinPageViewModel : ObservableObject
{
    private readonly IConfigService _configService;
    private readonly MusicSkinRepository _skinRepository;
    private readonly MusicSkinPackageImporter _skinImporter;
    private readonly MusicOverlayPresenter _overlayPresenter;
    private readonly MainWindowViewModel _shell;
    private readonly Dictionary<string, ImageSource?> _thumbnailCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _skinLoadCts;

    [ObservableProperty] private IReadOnlyList<SkinGalleryItem> _allSkins = [];
    [ObservableProperty] private IReadOnlyList<SkinGalleryItem> _filteredSkins = [];
    [ObservableProperty] private SkinGalleryItem? _selectedSkin;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private MusicSkin _previewSkin = MusicSkin.Default;
    [ObservableProperty] private MusicOverlayConfig _previewOverlayConfig = new();
    [ObservableProperty] private bool _isDemoPlaying = true;
    [ObservableProperty] private bool _isLoadingSkin;
    [ObservableProperty] private string _loadDiagnostic = "";
    [ObservableProperty] private string _statusMessage = "";

    public InstrumentSkinPageViewModel(
        IConfigService configService,
        MusicSkinRepository skinRepository,
        MusicOverlayPresenter overlayPresenter,
        MainWindowViewModel shell)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _skinRepository = skinRepository ?? throw new ArgumentNullException(nameof(skinRepository));
        _overlayPresenter = overlayPresenter ?? throw new ArgumentNullException(nameof(overlayPresenter));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _skinImporter = new MusicSkinPackageImporter(_skinRepository);
        _previewOverlayConfig = _configService.Config.MusicOverlay.Clone();
    }

    private MusicOverlayEffectsConfig Effects => _configService.Config.MusicOverlay.Effects;

    public string ActiveSkinId => _configService.Config.MusicOverlay.SkinId;

    public bool IsSelectedSkinEquipped => SelectedSkin is not null &&
        IsSkinIdMatch(SelectedSkin.Info.Id, ActiveSkinId);

    public string ApplyButtonText => IsSelectedSkinEquipped ? "当前已装备" : "装备此皮肤";

    public bool CanApplySelectedSkin => SelectedSkin is not null && !IsSelectedSkinEquipped;

    public string DemoPlayButtonText => IsDemoPlaying ? "暂停示例" : "播放示例";

    public SymbolRegular DemoPlaySymbol => IsDemoPlaying
        ? SymbolRegular.Pause24
        : SymbolRegular.Play24;

    public string SkinCountText => $"{FilteredSkins.Count} / {AllSkins.Count}";

    public bool ShowBackgroundDeco
    {
        get => Effects.ShowBackgroundDeco;
        set => UpdateEffects(e => e.ShowBackgroundDeco = value, nameof(ShowBackgroundDeco));
    }

    public double BackgroundOpacity
    {
        get => Effects.BackgroundOpacity;
        set => UpdateEffects(e => e.BackgroundOpacity = Math.Clamp(value, 0.0, 1.0), nameof(BackgroundOpacity));
    }

    public double EffectIntensity
    {
        get => Effects.Intensity;
        set => UpdateEffects(e => e.Intensity = Math.Clamp(value, 0.1, 1.0), nameof(EffectIntensity));
    }

    public bool ShowKeyLabels
    {
        get => Effects.ShowKeyLabels;
        set => UpdateEffects(e => e.ShowKeyLabels = value, nameof(ShowKeyLabels));
    }

    public bool SyncLines
    {
        get => Effects.SyncLines;
        set => UpdateEffects(e => e.SyncLines = value, nameof(SyncLines));
    }

    public bool HoldGlow
    {
        get => Effects.HoldGlow;
        set => UpdateEffects(e => e.HoldGlow = value, nameof(HoldGlow));
    }

    public bool HitBursts
    {
        get => Effects.HitBursts;
        set => UpdateEffects(e => e.HitBursts = value, nameof(HitBursts));
    }

    public bool LaneGuides
    {
        get => Effects.LaneGuides;
        set => UpdateEffects(e => e.LaneGuides = value, nameof(LaneGuides));
    }

    public event EventHandler? DemoResetRequested;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnIsDemoPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(DemoPlayButtonText));
        OnPropertyChanged(nameof(DemoPlaySymbol));
    }

    partial void OnSelectedSkinChanged(SkinGalleryItem? value)
    {
        OnPropertyChanged(nameof(IsSelectedSkinEquipped));
        OnPropertyChanged(nameof(ApplyButtonText));
        OnPropertyChanged(nameof(CanApplySelectedSkin));
        if (value is not null)
        {
            _ = LoadPreviewSkinAsync(value.Info.Id);
        }
    }

    public async Task OnPageLoadedAsync()
    {
        RefreshOverlayPreviewConfig();
        await LoadSkinsAsync(CancellationToken.None);
    }

    public void OnPageUnloaded()
    {
        CancelSkinLoad();
    }

    private void RefreshOverlayPreviewConfig()
    {
        PreviewOverlayConfig = _configService.Config.MusicOverlay.Clone();
        OnPropertyChanged(nameof(ShowBackgroundDeco));
        OnPropertyChanged(nameof(BackgroundOpacity));
        OnPropertyChanged(nameof(EffectIntensity));
        OnPropertyChanged(nameof(ShowKeyLabels));
        OnPropertyChanged(nameof(SyncLines));
        OnPropertyChanged(nameof(HoldGlow));
        OnPropertyChanged(nameof(HitBursts));
        OnPropertyChanged(nameof(LaneGuides));
        OnPropertyChanged(nameof(ActiveSkinId));
        OnPropertyChanged(nameof(IsSelectedSkinEquipped));
        OnPropertyChanged(nameof(ApplyButtonText));
        OnPropertyChanged(nameof(CanApplySelectedSkin));
    }

    private void UpdateEffects(Action<MusicOverlayEffectsConfig> edit, string propertyName)
    {
        try
        {
            edit(_configService.Config.MusicOverlay.Effects);
            _configService.Save();
            OnPropertyChanged(propertyName);
            var snapshot = _configService.Config.MusicOverlay.Clone();
            PreviewOverlayConfig = snapshot;
            _ = _overlayPresenter.ApplySettingsAsync(snapshot);
        }
        catch (Exception ex)
        {
            StatusMessage = "保存光效配置失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void ResetVisualDefaults()
    {
        try
        {
            _configService.Config.MusicOverlay.Effects = new MusicOverlayEffectsConfig();
            _configService.Save();
            var snapshot = _configService.Config.MusicOverlay.Clone();
            RefreshOverlayPreviewConfig();
            _ = _overlayPresenter.ApplySettingsAsync(snapshot);
            StatusMessage = "已恢复默认皮肤光效与背景设置";
        }
        catch (Exception ex)
        {
            StatusMessage = "重置失败：" + ex.Message;
        }
    }

    private async Task LoadSkinsAsync(CancellationToken token)
    {
        var infos = await Task.Run(_skinRepository.GetAvailableSkins, token);
        token.ThrowIfCancellationRequested();

        string activeId = ActiveSkinId;
        string? prevSelectedId = SelectedSkin?.Info.Id;

        var items = infos.Select(info =>
        {
            var thumb = GetOrCreateThumbnail(info);
            bool equipped = IsSkinIdMatch(info.Id, activeId);
            return new SkinGalleryItem(info, thumb, equipped);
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
                item.Info.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Info.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        FilteredSkins = filtered;
        OnPropertyChanged(nameof(SkinCountText));

        string? targetId = preferredId ?? SelectedSkin?.Info.Id ?? ActiveSkinId;
        var next = filtered.FirstOrDefault(s => IsSkinIdMatch(s.Info.Id, targetId))
                   ?? filtered.FirstOrDefault();
        if (!ReferenceEquals(SelectedSkin, next))
        {
            SelectedSkin = next;
        }
        else if (next is not null)
        {
            _ = LoadPreviewSkinAsync(next.Info.Id);
        }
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
            var result = await _skinRepository.LoadSkinResultAsync(skinId, MusicSkinDecodeSize.Preview, cts.Token);
            if (cts.IsCancellationRequested)
                return;
            PreviewSkin = result.Skin;
            LoadDiagnostic = result.Diagnostic ?? "";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LoadDiagnostic = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_skinLoadCts, cts))
            {
                IsLoadingSkin = false;
            }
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
    private async Task ApplySelectedSkinAsync()
    {
        if (SelectedSkin is not { } item)
            return;

        try
        {
            _configService.Config.MusicOverlay.SkinId = item.Info.Id;
            _configService.Save();

            foreach (var skin in AllSkins)
            {
                skin.IsEquipped = IsSkinIdMatch(skin.Info.Id, item.Info.Id);
            }

            OnPropertyChanged(nameof(ActiveSkinId));
            OnPropertyChanged(nameof(IsSelectedSkinEquipped));
            OnPropertyChanged(nameof(ApplyButtonText));
            OnPropertyChanged(nameof(CanApplySelectedSkin));

            var snapshot = _configService.Config.MusicOverlay.Clone();
            PreviewOverlayConfig = snapshot;
            await _overlayPresenter.ApplySettingsAsync(snapshot);
            StatusMessage = $"已装备皮肤：{item.DisplayTitle}";
        }
        catch (Exception ex)
        {
            StatusMessage = "应用皮肤失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void ToggleDemoPlayback() => IsDemoPlaying = !IsDemoPlaying;

    [RelayCommand]
    private void ResetDemo() => DemoResetRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task RefreshSkinsAsync()
    {
        try
        {
            _thumbnailCache.Clear();
            await LoadSkinsAsync(CancellationToken.None);
            StatusMessage = "已刷新皮肤列表";
        }
        catch (Exception ex)
        {
            StatusMessage = "刷新皮肤列表失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task ImportSkinAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择本地 ZIP 皮肤包",
            Filter = "皮肤包 (*.zip)|*.zip",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            StatusMessage = "正在校验并导入皮肤包...";
            var imported = await _skinImporter.ImportAsync(dialog.FileName, CancellationToken.None);
            _configService.Config.MusicOverlay.SkinId = imported.Id;
            _configService.Save();

            _thumbnailCache.Clear();
            await LoadSkinsAsync(CancellationToken.None);

            SelectedSkin = FilteredSkins.FirstOrDefault(s => IsSkinIdMatch(s.Info.Id, imported.Id))
                           ?? SelectedSkin;

            var snapshot = _configService.Config.MusicOverlay.Clone();
            PreviewOverlayConfig = snapshot;
            await _overlayPresenter.ApplySettingsAsync(snapshot);

            StatusMessage = string.IsNullOrWhiteSpace(imported.CleanupWarning)
                ? $"已导入并装备皮肤：{imported.DisplayName}"
                : $"已导入皮肤：{imported.DisplayName}（{imported.CleanupWarning}）";
        }
        catch (Exception ex)
        {
            StatusMessage = "导入皮肤失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void OpenSkinsDirectory()
    {
        try
        {
            Directory.CreateDirectory(_skinRepository.SkinsDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _skinRepository.SkinsDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = "打开皮肤目录失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void BackToAutoInstrument() => _shell.NavigateByKeyCommand.Execute("Music");

    private ImageSource? GetOrCreateThumbnail(MusicSkinInfo info)
    {
        string key = info.Id;
        if (_thumbnailCache.TryGetValue(key, out var cached))
            return cached;

        var image = info.IconSource ?? InstrumentPlayfieldVisuals.CreateStylizedThumbnail(info);
        _thumbnailCache[key] = image;
        return image;
    }

    public static bool IsSkinIdMatch(string? id1, string? id2)
    {
        if (string.Equals(id1, id2, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(id1) || string.IsNullOrWhiteSpace(id2)) return false;

        static string Normalize(string id)
        {
            string s = id.Trim();
            if (s.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
                s = s.Substring("builtin:".Length);
            if (string.Equals(s, "default", StringComparison.OrdinalIgnoreCase))
                return "default";
            return s;
        }

        return string.Equals(Normalize(id1), Normalize(id2), StringComparison.OrdinalIgnoreCase);
    }

    public sealed partial class SkinGalleryItem : ObservableObject
    {
        public SkinGalleryItem(MusicSkinInfo info, ImageSource? thumbnail, bool isEquipped)
        {
            Info = info;
            Thumbnail = thumbnail;
            _isEquipped = isEquipped;
        }

        public MusicSkinInfo Info { get; }
        public ImageSource? Thumbnail { get; }

        [ObservableProperty]
        private bool _isEquipped;

        public string DisplayTitle => string.IsNullOrWhiteSpace(Info.DisplayName) ? Info.Id : Info.DisplayName;

        public string Description => string.IsNullOrWhiteSpace(Info.Description)
            ? "自定义谱面主题皮肤"
            : Info.Description;
    }
}
