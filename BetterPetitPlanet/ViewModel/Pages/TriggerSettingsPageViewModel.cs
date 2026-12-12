using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoDialogue;
using BetterPetitPlanet.GameTask.AutoPick;
using Serilog;

namespace BetterPetitPlanet.ViewModel.Pages;

public partial class TriggerSettingsPageViewModel : ObservableObject, IDisposable
{
    private readonly IConfigService _configService;
    private readonly AutoPickTrigger? _autoPickTrigger;
    private readonly AutoDialogueTrigger? _autoDialogueTrigger;
    private readonly GameTaskManager? _taskManager;
    private bool _isSyncingFromTrigger;
    private bool _isLoading;

    private const string TriggerModeSmartLabel = "智能拾取";
    private const string TriggerModeSingleTapLabel = "单次拾取";
    private const string TriggerModeAlwaysHoldLabel = "长按拾取";

    [ObservableProperty]
    private bool _autoPickEnabled;

    [ObservableProperty]
    private string _selectedTriggerMode = TriggerModeSmartLabel;

    [ObservableProperty]
    private bool _autoDialogueEnabled;

    [ObservableProperty]
    private bool _skipNewSpeciesPopup = true;

    [ObservableProperty]
    private int _dialogueClickIntervalMs = 220;

    [ObservableProperty]
    private int _dialogueMaxConsecutiveClicks = 10;

    [ObservableProperty]
    private bool _fastPrescreenEnabled = true;

    [ObservableProperty]
    private bool _itemNameRecognitionEnabled;

    [ObservableProperty]
    private string _selectedOcrEngine = "DirectML";

    [ObservableProperty]
    private string _selectedPickKey = "F";

    [ObservableProperty]
    private int _pressDurationMs = 40;

    [ObservableProperty]
    private int _cooldownMs = 50;

    [ObservableProperty]
    private string _newWhitelistKeyword = string.Empty;

    [ObservableProperty]
    private string _newBlacklistKeyword = string.Empty;

    public ObservableCollection<string> WhitelistKeywords { get; } = [];
    public ObservableCollection<string> BlacklistKeywords { get; } = [];

    public List<string> AvailableOcrEngines { get; } = ["DirectML", "Paddle", "Rapid*"];
    public List<string> AvailablePickKeys { get; } = ["F", "E", "G", "空格"];
    public List<string> AvailableTriggerModes { get; } = [TriggerModeSmartLabel, TriggerModeSingleTapLabel, TriggerModeAlwaysHoldLabel];

    public TriggerSettingsPageViewModel(
        IConfigService configService,
        AutoPickTrigger? autoPickTrigger = null,
        GameTaskManager? taskManager = null,
        AutoDialogueTrigger? autoDialogueTrigger = null)
    {
        _configService = configService;
        _autoPickTrigger = autoPickTrigger;
        _autoDialogueTrigger = autoDialogueTrigger;
        _taskManager = taskManager;
        LoadFromConfig();

        if (_autoPickTrigger != null)
        {
            _autoPickTrigger.StateChanged += OnAutoPickTriggerStateChanged;
        }
        if (_autoDialogueTrigger != null)
        {
            _autoDialogueTrigger.StateChanged += OnAutoDialogueTriggerStateChanged;
        }
    }

    public void SyncWithTrigger()
    {
        if (_autoPickTrigger != null && AutoPickEnabled != _autoPickTrigger.IsEnabled)
        {
            _isSyncingFromTrigger = true;
            try
            {
                AutoPickEnabled = _autoPickTrigger.IsEnabled;
            }
            finally
            {
                _isSyncingFromTrigger = false;
            }
        }
        if (_autoDialogueTrigger != null && AutoDialogueEnabled != _autoDialogueTrigger.IsEnabled)
        {
            _isSyncingFromTrigger = true;
            try
            {
                AutoDialogueEnabled = _autoDialogueTrigger.IsEnabled;
            }
            finally
            {
                _isSyncingFromTrigger = false;
            }
        }
    }

    private void OnAutoDialogueTriggerStateChanged(bool enabled)
    {
        void Update()
        {
            if (AutoDialogueEnabled != enabled)
            {
                _isSyncingFromTrigger = true;
                try
                {
                    AutoDialogueEnabled = enabled;
                }
                finally
                {
                    _isSyncingFromTrigger = false;
                }
            }
        }

        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.Invoke(Update);
        }
        else
        {
            Update();
        }
    }

    private void OnAutoPickTriggerStateChanged(bool enabled)
    {
        void Update()
        {
            if (AutoPickEnabled != enabled)
            {
                _isSyncingFromTrigger = true;
                try
                {
                    AutoPickEnabled = enabled;
                }
                finally
                {
                    _isSyncingFromTrigger = false;
                }
            }
        }

        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.Invoke(Update);
        }
        else
        {
            Update();
        }
    }

    private void LoadFromConfig()
    {
        _isLoading = true;
        try
        {
            var cfg = _configService.Config.AutoPick;
            AutoPickEnabled = cfg.Enabled;
            SelectedTriggerMode = cfg.TriggerMode switch
            {
                AutoPickTriggerMode.SingleTap => TriggerModeSingleTapLabel,
                AutoPickTriggerMode.AlwaysHold => TriggerModeAlwaysHoldLabel,
                _ => TriggerModeSmartLabel
            };
            FastPrescreenEnabled = cfg.FastPrescreenEnabled;
            ItemNameRecognitionEnabled = cfg.ItemNameRecognition.Enabled;
            if (cfg.OcrEngine.StartsWith("Rapid", System.StringComparison.OrdinalIgnoreCase))
            {
                SelectedOcrEngine = "Rapid*";
            }
            else if (cfg.OcrEngine.StartsWith("Paddle", System.StringComparison.OrdinalIgnoreCase))
            {
                SelectedOcrEngine = "Paddle";
            }
            else
            {
                SelectedOcrEngine = "DirectML";
            }
            SelectedPickKey = cfg.PickKey;
            PressDurationMs = cfg.PressDurationMs;
            CooldownMs = cfg.CooldownMs;

            WhitelistKeywords.Clear();
            var rawWhitelist = cfg.Whitelist ?? AutoPickConfig.DefaultWhitelist;
            foreach (var w in rawWhitelist)
            {
                var trimmed = w?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !WhitelistKeywords.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    WhitelistKeywords.Add(trimmed);
                }
            }

            BlacklistKeywords.Clear();
            var rawBlacklist = cfg.Blacklist ?? AutoPickConfig.DefaultBlacklist;
            foreach (var b in rawBlacklist)
            {
                var trimmed = b?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !BlacklistKeywords.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    BlacklistKeywords.Add(trimmed);
                }
            }

            if (_autoPickTrigger != null)
            {
                _autoPickTrigger.IsEnabled = AutoPickEnabled;
            }

            var dialogueCfg = _configService.Config.AutoDialogue;
            AutoDialogueEnabled = dialogueCfg.Enabled;
            SkipNewSpeciesPopup = dialogueCfg.SkipNewSpeciesPopup;
            DialogueClickIntervalMs = dialogueCfg.ClickIntervalMs;
            DialogueMaxConsecutiveClicks = dialogueCfg.MaxConsecutiveClicks;
            if (_autoDialogueTrigger != null)
            {
                _autoDialogueTrigger.IsEnabled = AutoDialogueEnabled;
            }
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void SaveToConfig()
    {
        if (_isLoading)
        {
            return;
        }

        var cfg = _configService.Config.AutoPick;
        cfg.Enabled = AutoPickEnabled;
        cfg.TriggerMode = SelectedTriggerMode switch
        {
            TriggerModeSingleTapLabel => AutoPickTriggerMode.SingleTap,
            TriggerModeAlwaysHoldLabel => AutoPickTriggerMode.AlwaysHold,
            _ => AutoPickTriggerMode.Smart
        };
        cfg.FastPrescreenEnabled = FastPrescreenEnabled;
        cfg.ItemNameRecognition.Enabled = ItemNameRecognitionEnabled;
        cfg.OcrEngine = SelectedOcrEngine.Replace("*", "").Trim();
        cfg.PickKey = SelectedPickKey;
        cfg.PressDurationMs = PressDurationMs;
        cfg.CooldownMs = CooldownMs;
        cfg.Whitelist = WhitelistKeywords.ToList();
        cfg.Blacklist = BlacklistKeywords.ToList();

        if (_autoPickTrigger != null)
        {
            _autoPickTrigger.IsEnabled = AutoPickEnabled;
        }

        var dialogueCfg = _configService.Config.AutoDialogue;
        dialogueCfg.Enabled = AutoDialogueEnabled;
        dialogueCfg.SkipNewSpeciesPopup = SkipNewSpeciesPopup;
        dialogueCfg.ClickIntervalMs = Math.Max(80, DialogueClickIntervalMs);
        dialogueCfg.MaxConsecutiveClicks = Math.Max(1, DialogueMaxConsecutiveClicks);
        if (_autoDialogueTrigger != null)
        {
            _autoDialogueTrigger.IsEnabled = AutoDialogueEnabled;
        }

        _configService.Save();
    }

    [RelayCommand]
    private void AddWhitelistKeyword()
    {
        var kw = NewWhitelistKeyword?.Trim();
        if (!string.IsNullOrWhiteSpace(kw) && !WhitelistKeywords.Contains(kw, StringComparer.OrdinalIgnoreCase))
        {
            WhitelistKeywords.Add(kw);
            SaveToConfig();
            NewWhitelistKeyword = string.Empty;
        }
    }

    [RelayCommand]
    private void RemoveWhitelistKeyword(string keyword)
    {
        if (!string.IsNullOrWhiteSpace(keyword) && WhitelistKeywords.Remove(keyword))
        {
            SaveToConfig();
        }
    }

    [RelayCommand]
    private void AddBlacklistKeyword()
    {
        var kw = NewBlacklistKeyword?.Trim();
        if (!string.IsNullOrWhiteSpace(kw) && !BlacklistKeywords.Contains(kw, StringComparer.OrdinalIgnoreCase))
        {
            BlacklistKeywords.Add(kw);
            SaveToConfig();
            NewBlacklistKeyword = string.Empty;
        }
    }

    [RelayCommand]
    private void RemoveBlacklistKeyword(string keyword)
    {
        if (!string.IsNullOrWhiteSpace(keyword) && BlacklistKeywords.Remove(keyword))
        {
            SaveToConfig();
        }
    }

    [RelayCommand]
    private void ResetKeywords()
    {
        WhitelistKeywords.Clear();
        foreach (var word in AutoPickConfig.DefaultWhitelist)
        {
            WhitelistKeywords.Add(word);
        }

        BlacklistKeywords.Clear();
        foreach (var word in AutoPickConfig.DefaultBlacklist)
        {
            BlacklistKeywords.Add(word);
        }

        SaveToConfig();
    }

    partial void OnAutoPickEnabledChanged(bool value)
    {
        if (_isLoading || _isSyncingFromTrigger)
        {
            return;
        }

        SaveToConfig();
        if (value)
        {
            _taskManager?.AcquireSession("AutoPick");
        }
        else
        {
            _taskManager?.ReleaseSession("AutoPick");
        }
    }
    partial void OnAutoDialogueEnabledChanged(bool value)
    {
        if (_isLoading || _isSyncingFromTrigger)
        {
            return;
        }

        SaveToConfig();
    }

    partial void OnSkipNewSpeciesPopupChanged(bool value) { if (!_isLoading) SaveToConfig(); }
    partial void OnDialogueClickIntervalMsChanged(int value) { if (!_isLoading) SaveToConfig(); }
    partial void OnDialogueMaxConsecutiveClicksChanged(int value) { if (!_isLoading) SaveToConfig(); }
    partial void OnFastPrescreenEnabledChanged(bool value) { if (!_isLoading) SaveToConfig(); }
    partial void OnSelectedTriggerModeChanged(string value) { if (!_isLoading) SaveToConfig(); }
    partial void OnSelectedOcrEngineChanged(string value) { if (!_isLoading) SaveToConfig(); }
    partial void OnItemNameRecognitionEnabledChanged(bool value) { if (!_isLoading) SaveToConfig(); }
    partial void OnSelectedPickKeyChanged(string value) { if (!_isLoading) SaveToConfig(); }
    partial void OnPressDurationMsChanged(int value) { if (!_isLoading) SaveToConfig(); }
    partial void OnCooldownMsChanged(int value) { if (!_isLoading) SaveToConfig(); }

    public void Dispose()
    {
        if (_autoPickTrigger != null)
        {
            _autoPickTrigger.StateChanged -= OnAutoPickTriggerStateChanged;
        }
        if (_autoDialogueTrigger != null)
        {
            _autoDialogueTrigger.StateChanged -= OnAutoDialogueTriggerStateChanged;
        }
    }
}
