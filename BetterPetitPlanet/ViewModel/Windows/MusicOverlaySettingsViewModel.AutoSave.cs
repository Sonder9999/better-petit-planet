using System;
using System.Threading.Tasks;
using System.Windows.Threading;
using Serilog;

namespace BetterPetitPlanet.ViewModel.Windows;

public partial class MusicOverlaySettingsViewModel
{
    private DispatcherTimer? _autoSaveTimer;

    private void StartOrResetAutoSaveTimer()
    {
        if (_disposed || _dispatcher == null || _dispatcher.HasShutdownStarted) return;
        if (_autoSaveTimer == null)
        {
            _autoSaveTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(400),
                DispatcherPriority.Background,
                OnAutoSaveTick,
                _dispatcher);
        }
        else
        {
            _autoSaveTimer.Stop();
        }
        _autoSaveTimer.Start();
    }

    private void StopAutoSaveTimer()
    {
        if (_autoSaveTimer == null) return;
        _autoSaveTimer.Stop();
    }

    private void OnAutoSaveTick(object? sender, EventArgs e)
    {
        StopAutoSaveTimer();
        if (_disposed || _isApplying) return;
        if (IsDirty && !HasValidationError)
        {
            FireAndForget(ApplyCoreAsync(isAutoSave: true), "自动保存");
        }
    }

    /// <summary>
    /// 异步落盘，建议由窗口 OnClosing 调用，确保在 UI 线程 async 上下文中执行。
    /// 不要再在 UI 线程上同步等待。
    /// </summary>
    public async Task FlushAutoSaveAsync()
    {
        if (_disposed) return;
        StopAutoSaveTimer();
        if (!IsDirty || HasValidationError) return;

        string? error = ValidateDraft();
        if (error != null) return;

        var snapshot = CreateSnapshot();
        if (_presenter != null)
            await _presenter.ApplySettingsAsync(snapshot);
        else
            await _configService.SaveMusicOverlayAsync(snapshot);

        if (_disposed) return;
        IsDirty = ComputeIsDirty();
        StatusMessage = "谱面设置已自动保存并生效";
    }

    /// <summary>
    /// 兼容入口：仅用于非 UI 线程的同步兜底场景。
    /// UI 线程请改用 <see cref="FlushAutoSaveAsync"/>。
    /// </summary>
    [Obsolete("UI 线程请使用 FlushAutoSaveAsync，避免阻塞消息泵。")]
    public void FlushAutoSave()
    {
        if (_disposed || _isApplying) return;
        if (_autoSaveTimer == null || !_autoSaveTimer.IsEnabled) return;
        StopAutoSaveTimer();
        if (!IsDirty || HasValidationError) return;

        try
        {
            string? error = ValidateDraft();
            if (error != null) return;

            var snapshot = CreateSnapshot();
            Task saveTask = _presenter != null
                ? _presenter.ApplySettingsAsync(snapshot)
                : _configService.SaveMusicOverlayAsync(snapshot);

            saveTask.GetAwaiter().GetResult();
            IsDirty = ComputeIsDirty();
            StatusMessage = "谱面设置已自动保存并生效";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "FlushAutoSave 失败");
        }
    }
}