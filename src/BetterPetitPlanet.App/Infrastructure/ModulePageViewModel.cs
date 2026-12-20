using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.App.Infrastructure;

public abstract partial class ModulePageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, string moduleId) : PreviewPageViewModel(text, lifetime, capture)
{
    protected IAutomationHost Host { get; } = host;
    protected virtual string ActiveModuleId => moduleId;
    private ModuleStatus? _moduleStatus;
    public bool IsRunning => _moduleStatus?.IsActive == true;
    public string ModuleStatusText => Text.Get($"UI.ModuleStatus.{_moduleStatus?.Code ?? ModuleStatusCode.Stopped}");
    public string ModuleReasonText => _moduleStatus?.Parameters.Reason is { } reason && reason != GuardStopReason.None
        ? Text.Get($"UI.Guard.{reason}") : "";

    protected override void OnPreviewTick()
    {
        var status = Host.GetStatuses().FirstOrDefault(item => item.ModuleId == ActiveModuleId);
        if (ReferenceEquals(_moduleStatus, status))
            return;
        _moduleStatus = status;
        NotifyModuleStatus();
        OnTelemetry(status?.Telemetry);
    }

    protected virtual void OnTelemetry(AutomationTelemetry? telemetry) { }

    protected override void RefreshText()
    {
        base.RefreshText();
        NotifyModuleStatus();
    }

    private void NotifyModuleStatus() =>
        OnPropertiesChanged(nameof(IsRunning), nameof(ModuleStatusText), nameof(ModuleReasonText), nameof(IsStopped));

    public bool IsStopped => !IsRunning;

    [RelayCommand]
    protected virtual void Start()
    {
        if (!Host.StartModule(ActiveModuleId))
            SetStatus("UI.Error.ModuleStart");
        else
            SetStatus(null);
        OnPreviewTick();
    }

    [RelayCommand]
    protected void Stop()
    {
        Host.StopModule(ActiveModuleId);
        OnPreviewTick();
    }
}
