using System.Collections.ObjectModel;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.StaminaGuard;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class TriggerSettingsPageViewModel(UILocalization text, AppLifetime lifetime, IConfigService config,
    IAutomationHost host, ShellAutomation automation, PickupOCR pickupOCR) : PageViewModel(text, lifetime)
{
    [ObservableProperty] private string _newWhitelistKeyword = string.Empty;
    [ObservableProperty] private string _newBlacklistKeyword = string.Empty;

    public ObservableCollection<string> WhitelistKeywords { get; } = [];
    public ObservableCollection<string> BlacklistKeywords { get; } = [];

    [RelayCommand]
    private void AddWhitelistKeyword()
    {
        string keyword = NewWhitelistKeyword.Trim();
        if (string.IsNullOrWhiteSpace(keyword) || WhitelistKeywords.Contains(keyword, StringComparer.OrdinalIgnoreCase))
            return;
        WhitelistKeywords.Add(keyword);
        SaveKeywordFilters();
        NewWhitelistKeyword = string.Empty;
    }

    [RelayCommand]
    private void RemoveWhitelistKeyword(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword) || !WhitelistKeywords.Remove(keyword))
            return;
        SaveKeywordFilters();
    }

    [RelayCommand]
    private void AddBlacklistKeyword()
    {
        string keyword = NewBlacklistKeyword.Trim();
        if (string.IsNullOrWhiteSpace(keyword) || BlacklistKeywords.Contains(keyword, StringComparer.OrdinalIgnoreCase))
            return;
        BlacklistKeywords.Add(keyword);
        SaveKeywordFilters();
        NewBlacklistKeyword = string.Empty;
    }

    [RelayCommand]
    private void RemoveBlacklistKeyword(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword) || !BlacklistKeywords.Remove(keyword))
            return;
        SaveKeywordFilters();
    }

    [RelayCommand]
    private void ResetKeywords()
    {
        TryChange(() => config.Update(current => current with
        {
            AutoPick = current.AutoPick with { WhitelistKeywords = null, BlacklistKeywords = null }
        }));
        LoadKeywordFilters();
    }

    private void LoadKeywordFilters()
    {
        var settings = config.Config;
        string locale = settings.GetActiveClientProfile().ClientLocale ?? "zh-Hans";
        var (defaultWhitelist, defaultBlacklist) = pickupOCR.GetDefaultKeywords(locale);
        IReadOnlyList<string> whitelist = settings.AutoPick.WhitelistKeywords is { } customW ? customW : defaultWhitelist;
        IReadOnlyList<string> blacklist = settings.AutoPick.BlacklistKeywords is { } customB ? customB : defaultBlacklist;

        WhitelistKeywords.Clear();
        foreach (string item in whitelist)
        {
            string trimmed = item.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !WhitelistKeywords.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                WhitelistKeywords.Add(trimmed);
        }

        BlacklistKeywords.Clear();
        foreach (string item in blacklist)
        {
            string trimmed = item.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !BlacklistKeywords.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                BlacklistKeywords.Add(trimmed);
        }
    }

    private void SaveKeywordFilters() => TryChange(() => config.Update(current => current with
    {
        AutoPick = current.AutoPick with
        {
            WhitelistKeywords = WhitelistKeywords.ToArray(),
            BlacklistKeywords = BlacklistKeywords.ToArray()
        }
    }));
    public bool AutoPickEnabled
    {
        get => IsRunning("auto-pick");
        set => SetRunning("auto-pick", value);
    }

    public bool AutoDialogueEnabled
    {
        get => IsRunning("auto-dialogue");
        set => SetRunning("auto-dialogue", value);
    }

    public bool StaminaGuardEnabled
    {
        get => config.Config.Stamina.AutoEatEnabled;
        set
        {
            if (value == StaminaGuardEnabled && value == IsRunning(StaminaGuardModule.Id))
                return;
            TryChange(() => SetStatus(!automation.SetRunning(StaminaGuardModule.Id, value) && value ? "UI.Error.ModuleStart" : null));
            RefreshRunningState();
        }
    }

    public string StaminaText => automation.DescribeStamina(Text);

    public int EatDelayMs
    {
        get => config.Config.Stamina.AutoEatDelayMs;
        set
        {
            if (value == EatDelayMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                Stamina = current.Stamina with { AutoEatDelayMs = Math.Clamp(value, 0, 30_000) }
            }));
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void AcknowledgeRestocked()
    {
        bool accepted = host.AcknowledgeStaminaRestocked();
        SetStatus(accepted ? "UI.Stamina.Restocked" : "UI.Stamina.RestockUnavailable");
        OnPropertyChanged(nameof(StaminaText));
    }

    private bool IsRunning(string id) => host.GetStatuses().Any(status => status.ModuleId == id && status.IsActive);

    private void SetRunning(string id, bool value)
    {
        if (value != IsRunning(id))
        {
            TryChange(() => SetStatus(!automation.SetRunning(id, value) && value ? "UI.Error.ModuleStart" : null));
            RefreshRunningState();
        }
    }

    private void RefreshRunningState() =>
        OnPropertiesChanged(nameof(AutoPickEnabled), nameof(AutoDialogueEnabled), nameof(StaminaGuardEnabled), nameof(StaminaText));

    private static readonly PickKeyChoice[] DefaultPickKeys = Enum.GetValues<System.Windows.Input.Key>()
        .Where(key => key is >= System.Windows.Input.Key.A and <= System.Windows.Input.Key.Z)
        .Select(key => new PickKeyChoice((ushort)System.Windows.Input.KeyInterop.VirtualKeyFromKey(key), key.ToString()))
        .ToArray();

    public IReadOnlyList<PickKeyChoice> AvailablePickKeys =>
        DefaultPickKeys.Any(choice => choice.Value == SelectedPickKey)
            ? DefaultPickKeys
            : [.. DefaultPickKeys, new(SelectedPickKey, System.Windows.Input.KeyInterop.KeyFromVirtualKey(SelectedPickKey).ToString())];

    public ushort SelectedPickKey
    {
        get => config.Config.GameKeys.Interact;
        set
        {
            if (value == SelectedPickKey || !DefaultPickKeys.Any(choice => choice.Value == value))
                return;
            TryChange(() => config.Update(current => current with
            {
                GameKeys = current.GameKeys.WithBinding(GameAction.Interact, value)
            }));
            OnPropertyChanged();
        }
    }

    public sealed record PickKeyChoice(ushort Value, string Label);

    public IReadOnlyList<LocalizedChoice<AutoPickTriggerMode>> PickModes { get; } =
        Enum.GetValues<AutoPickTriggerMode>().Select(mode => text.Choice(mode, $"UI.Trigger.Mode.{mode}")).ToArray();

    public AutoPickTriggerMode PickMode
    {
        get => config.Config.AutoPick.TriggerMode;
        set
        {
            if (value == PickMode || !Enum.IsDefined(value))
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoPick = current.AutoPick with { TriggerMode = value }
            }));
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanEditTapDuration));
        }
    }

    public bool CanEditTapDuration => PickMode != AutoPickTriggerMode.AlwaysHold;

    public int AutoPickPressMs
    {
        get => config.Config.AutoPick.PressDurationMs;
        set
        {
            if (value == AutoPickPressMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoPick = current.AutoPick with { PressDurationMs = Math.Clamp(value, 10, 125) }
            }));
            OnPropertyChanged();
        }
    }

    public int AutoPickCooldownMs
    {
        get => config.Config.AutoPick.CooldownMs;
        set
        {
            if (value == AutoPickCooldownMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoPick = current.AutoPick with { CooldownMs = Math.Clamp(value, 0, 5_000) }
            }));
            OnPropertyChanged();
        }
    }

    public bool AutoPickOCR
    {
        get => config.Config.AutoPick.RecognizeItemNames;
        set
        {
            if (value == AutoPickOCR)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoPick = current.AutoPick with { RecognizeItemNames = value }
            }));
            OnPropertyChanged();
        }
    }

    public int DialogueIntervalMs
    {
        get => config.Config.AutoDialogue.ClickIntervalMs;
        set
        {
            if (value == DialogueIntervalMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                AutoDialogue = current.AutoDialogue with { ClickIntervalMs = Math.Clamp(value, 100, 5_000) }
            }));
            OnPropertyChanged();
        }
    }

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        LoadKeywordFilters();
        OnPropertiesChanged(nameof(PickMode), nameof(CanEditTapDuration), nameof(AutoPickPressMs), nameof(AutoPickCooldownMs), nameof(AutoPickOCR), nameof(DialogueIntervalMs),
            nameof(AvailablePickKeys), nameof(SelectedPickKey), nameof(StaminaGuardEnabled), nameof(EatDelayMs), nameof(StaminaText));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        do { RefreshRunningState(); }
        while (await timer.WaitForNextTickAsync(token));
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertyChanged(nameof(StaminaText));
    }
}
