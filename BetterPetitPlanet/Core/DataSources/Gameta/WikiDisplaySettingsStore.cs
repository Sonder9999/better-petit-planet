using System;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

/// <summary>
/// 百科图鉴各详情页栏目显示开关（支持前端实时勾选预览并持久化至 data/wiki_display_settings.json）。
/// </summary>
public sealed partial class WikiDisplaySettingsStore : ObservableObject
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _filePath;
    private bool _isLoading;

    // 菜谱详情页可选栏目（基础信息卡片必选）
    [ObservableProperty] private bool _showRecipeIngredients = true;
    [ObservableProperty] private bool _showRecipeEffects = true;
    [ObservableProperty] private bool _showRecipeMasteryLevels = true;
    [ObservableProperty] private bool _showRecipeObtainWays = true;

    // 友邻详情页可选栏目（基础角色卡片必选）
    [ObservableProperty] private bool _showNeighborBondLevels = true;
    [ObservableProperty] private bool _showNeighborLovesAndLikes = true;
    [ObservableProperty] private bool _showNeighborGifts = true;
    [ObservableProperty] private bool _showNeighborKeepsakes = true;
    [ObservableProperty] private bool _showNeighborJourney = true;
    [ObservableProperty] private bool _showNeighborHouses = true;

    // 星海地图星屿详情页可选栏目（基础实景卡片必选）
    [ObservableProperty] private bool _showIsletSpecialties = true;
    [ObservableProperty] private bool _showIsletCreatures = true;
    [ObservableProperty] private bool _showIsletSkills = true;

    // 星海地图物产图鉴联动过滤选项
    [ObservableProperty] private bool _hideCollectedIsletItems = false;
    [ObservableProperty] private bool _hideCommonIsletItems = true;

    public WikiDisplaySettingsStore()
        : this(Path.Combine(AppPathResolver.InstallRoot, "data", "wiki_display_settings.json"))
    {
    }

    internal WikiDisplaySettingsStore(string filePath)
    {
        _filePath = filePath;
        LoadFromDisk();
    }

    partial void OnShowRecipeIngredientsChanged(bool value) => Persist();
    partial void OnShowRecipeEffectsChanged(bool value) => Persist();
    partial void OnShowRecipeMasteryLevelsChanged(bool value) => Persist();
    partial void OnShowRecipeObtainWaysChanged(bool value) => Persist();
    partial void OnShowNeighborBondLevelsChanged(bool value) => Persist();
    partial void OnShowNeighborLovesAndLikesChanged(bool value) => Persist();
    partial void OnShowNeighborGiftsChanged(bool value) => Persist();
    partial void OnShowNeighborKeepsakesChanged(bool value) => Persist();
    partial void OnShowNeighborJourneyChanged(bool value) => Persist();
    partial void OnShowNeighborHousesChanged(bool value) => Persist();
    partial void OnShowIsletSpecialtiesChanged(bool value) => Persist();
    partial void OnShowIsletCreaturesChanged(bool value) => Persist();
    partial void OnShowIsletSkillsChanged(bool value) => Persist();
    partial void OnHideCollectedIsletItemsChanged(bool value) => Persist();
    partial void OnHideCommonIsletItemsChanged(bool value) => Persist();

    private void LoadFromDisk()
    {
        _isLoading = true;
        try
        {
            if (!File.Exists(_filePath)) return;
            var dto = JsonSerializer.Deserialize<SettingsDto>(File.ReadAllText(_filePath), JsonOptions);
            if (dto is null) return;

            ShowRecipeIngredients = dto.ShowRecipeIngredients;
            ShowRecipeEffects = dto.ShowRecipeEffects;
            ShowRecipeMasteryLevels = dto.ShowRecipeMasteryLevels;
            ShowRecipeObtainWays = dto.ShowRecipeObtainWays;
            ShowNeighborBondLevels = dto.ShowNeighborBondLevels;
            ShowNeighborLovesAndLikes = dto.ShowNeighborLovesAndLikes;
            ShowNeighborGifts = dto.ShowNeighborGifts;
            ShowNeighborKeepsakes = dto.ShowNeighborKeepsakes;
            ShowNeighborJourney = dto.ShowNeighborJourney;
            ShowNeighborHouses = dto.ShowNeighborHouses;
            ShowIsletSpecialties = dto.ShowIsletSpecialties;
            ShowIsletCreatures = dto.ShowIsletCreatures;
            ShowIsletSkills = dto.ShowIsletSkills;
            HideCollectedIsletItems = dto.HideCollectedIsletItems;
            HideCommonIsletItems = dto.HideCommonIsletItems;
        }
        catch
        {
            // 文件损坏时保留默认值
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void Persist()
    {
        if (_isLoading) return;
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = new SettingsDto
            {
                ShowRecipeIngredients = ShowRecipeIngredients,
                ShowRecipeEffects = ShowRecipeEffects,
                ShowRecipeMasteryLevels = ShowRecipeMasteryLevels,
                ShowRecipeObtainWays = ShowRecipeObtainWays,
                ShowNeighborBondLevels = ShowNeighborBondLevels,
                ShowNeighborLovesAndLikes = ShowNeighborLovesAndLikes,
                ShowNeighborGifts = ShowNeighborGifts,
                ShowNeighborKeepsakes = ShowNeighborKeepsakes,
                ShowNeighborJourney = ShowNeighborJourney,
                ShowNeighborHouses = ShowNeighborHouses,
                ShowIsletSpecialties = ShowIsletSpecialties,
                ShowIsletCreatures = ShowIsletCreatures,
                ShowIsletSkills = ShowIsletSkills,
                HideCollectedIsletItems = HideCollectedIsletItems,
                HideCommonIsletItems = HideCommonIsletItems
            };
            File.WriteAllText(_filePath, JsonSerializer.Serialize(dto, JsonOptions));
        }
        catch
        {
            // 忽略磁盘写入异常
        }
    }

    private sealed class SettingsDto
    {
        public bool ShowRecipeIngredients { get; set; } = true;
        public bool ShowRecipeEffects { get; set; } = true;
        public bool ShowRecipeMasteryLevels { get; set; } = true;
        public bool ShowRecipeObtainWays { get; set; } = true;
        public bool ShowNeighborBondLevels { get; set; } = true;
        public bool ShowNeighborLovesAndLikes { get; set; } = true;
        public bool ShowNeighborGifts { get; set; } = true;
        public bool ShowNeighborKeepsakes { get; set; } = true;
        public bool ShowNeighborJourney { get; set; } = true;
        public bool ShowNeighborHouses { get; set; } = true;
        public bool ShowIsletSpecialties { get; set; } = true;
        public bool ShowIsletCreatures { get; set; } = true;
        public bool ShowIsletSkills { get; set; } = true;
        public bool HideCollectedIsletItems { get; set; } = false;
        public bool HideCommonIsletItems { get; set; } = true;
    }
}
