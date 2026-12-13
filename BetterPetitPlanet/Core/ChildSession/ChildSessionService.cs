using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.View.Windows;
using Serilog;

namespace BetterPetitPlanet.Core.ChildSession;

internal enum ChildSessionState { Stopped, CheckingEnv, Starting, Connecting, Connected, Disconnecting, Faulted }

internal sealed class ChildSessionAuthException(string message) : IOException(message);

internal sealed class ChildSessionService
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ChildSessionProcessLauncher _launcher;
    private readonly IConfigService _config;
    private ChildSessionWindow? _window;
    private RdpActiveXHost? _host;
    private CancellationTokenSource? _attempt;
    private TaskCompletionSource? _login;
    private uint? _id;
    private long _sequence;
    private string _latest = "";
    private ChildControlResponse? _snapshot;
    private string _detail = "";
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _poll;
    public Task Completion => _closed.Task;
    public ChildSessionState State { get; private set; }
    public ChildSessionConfig Settings => _config.Config.ChildSession;
    public string ProcessName => _config.Config.General.ProcessName;

    public ChildSessionService(IConfigService config)
    {
        _config = config;
        _launcher = new(config);
    }

    private void Update(ChildSessionState state, string detail = "")
    {
        State = state;
        _detail = detail;
        if (state != ChildSessionState.Connected) _window?.Unlock();
        Render();
    }

    private void Render() => _window?.Refresh(State, _id, _snapshot, _latest, _detail);

    public async Task StartAsync(bool settingsChanged = false)
    {
        await _operations.WaitAsync(_lifetime.Token);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _attempt = attempt;
        try
        {
            if (!settingsChanged && State == ChildSessionState.Connected)
            {
                _window!.ShowMonitor();
                return;
            }
            Update(ChildSessionState.CheckingEnv);
            var issues = ChildSessionEnvironmentCheck.Collect();
            if (issues.Count > 0)
                throw new InvalidOperationException(string.Join("\n", issues.Select(x => x.Detail)));
            Update(ChildSessionState.Starting);
            await Task.Run(ChildSessionRuntime.EnsureEnabled, attempt.Token);
            attempt.Token.ThrowIfCancellationRequested();
            bool newSession = ChildSessionRuntime.GetChildSessionId(true) == null;
            _window ??= new ChildSessionWindow(this);
            _poll ??= PollAsync(_lifetime.Token);
            _window.ShowMonitor();
            int retries = settingsChanged ? 2 : 3;
            for (int n = 0; ; n++)
            {
                try
                {
                    Disconnect();
                    Update(ChildSessionState.Connecting, n > 0 ? $"第 {n} 次重试" : "");
                    if (n > 0) await Task.Delay(1000 << (n - 1), attempt.Token);
                    attempt.Token.ThrowIfCancellationRequested();
                    _host = new RdpActiveXHost();
                    _host.DiagnosticEvent += OnDiagnostic;
                    _window.Attach(_host);
                    _login = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _host.ConnectToChildSession(Settings);
                    await _login.Task.WaitAsync(TimeSpan.FromSeconds(60), attempt.Token);
                    if (_host.ConnectedState != 1) throw new IOException("RDP 登录后已断开");
                    var id = ChildSessionRuntime.GetChildSessionId() ?? throw new IOException("子会话尚未就绪");
                    _host.SetWatchMode(Settings.WatchModeEnabled);
                    ApplyAudioMute();
                    if (_id != id)
                    {
                        _sequence = 0;
                        _latest = "";
                        _snapshot = null;
                    }
                    _id = id;
                    Update(ChildSessionState.Connected);
                    break;
                }
                catch (ChildSessionAuthException)
                {
                    throw;
                }
                catch (Exception ex) when (n < retries && !attempt.IsCancellationRequested)
                {
                    Log.Warning(ex, "桌面分身登录失败，准备重试");
                }
                finally { _login = null; }
            }

            if (newSession && !settingsChanged && !attempt.IsCancellationRequested)
            {
                if (Settings.AutoLaunchChildApp) await LaunchCoreAsync(true);
                attempt.Token.ThrowIfCancellationRequested();
                if (Settings.AutoLaunchGame) await LaunchCoreAsync(false);
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            Disconnect();
            Update(ChildSessionState.Stopped);
        }
        catch (Exception ex)
        {
            if (State != ChildSessionState.Connected)
            {
                Disconnect();
                Update(ChildSessionState.Faulted, ex.GetBaseException().Message);
            }
            throw;
        }
        finally
        {
            _attempt = null;
            _operations.Release();
        }
    }

    private void OnDiagnostic(object? sender, RdpActiveXEventArgs e)
    {
        if (sender != _host) return;
        string message = e.ToDiagnosticText();
        Log.Information("桌面分身 RDP {Event}", message);
        if (e.Name == "OnLoginComplete") _login?.TrySetResult();
        if (!e.IsTerminalFailure) return;
        if (_login != null)
        {
            Exception failure = IsAuthOrCancelFailure(e)
                ? new ChildSessionAuthException(message)
                : new IOException(message);
            _login.TrySetException(failure);
        }
        else if (State == ChildSessionState.Connected) Update(ChildSessionState.Faulted, message);
    }

    private static bool IsAuthOrCancelFailure(RdpActiveXEventArgs e)
    {
        if (e.Name == "OnLogonError") return true;
        var token = e.Code?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (e.Name == "OnDisconnected" && token is "1" or "2" or "2055" or "2308" or "2825") return true;
        return false;
    }

    public void ApplyWatchMode()
    {
        _window?.Unlock();
        _host?.SetWatchMode(Settings.WatchModeEnabled);
    }

    public void ApplyAudioMute() => ChildSessionAudioMute.SetCurrentProcessMuted(Settings.AudioMuted);

    public void Save() => _config.Save();

    private uint ConnectedId() => State == ChildSessionState.Connected && _id is { } id
        ? id : throw new InvalidOperationException("请先连接分身");

    public async Task LaunchAsync(bool assistant)
    {
        var id = ConnectedId();
        await _operations.WaitAsync(_lifetime.Token);
        try
        {
            if (ConnectedId() != id) throw new InvalidOperationException("目标会话已变化");
            await LaunchCoreAsync(assistant);
        }
        finally { _operations.Release(); }
    }

    private async Task LaunchCoreAsync(bool assistant)
    {
        var id = ConnectedId();
        if (assistant) await _launcher.LaunchAssistantAsync(id);
        else await _launcher.LaunchGameAsync(id);
    }

    public async Task CommandAsync(string command, string? module = null)
    {
        var id = ConnectedId();
        ChildSessionRuntime.Verify(id);
        var response = await ChildSessionControlClient.SendAsync(id, new(command, module, _sequence), _lifetime.Token);
        if (!response.Succeeded) throw new InvalidOperationException(response.Error);
        if (id == _id) Apply(response);
    }

    private void Apply(ChildControlResponse? snapshot)
    {
        _snapshot = snapshot;
        foreach (var entry in snapshot?.Logs ?? [])
        {
            if (entry.Sequence <= _sequence) continue;
            _sequence = entry.Sequence;
            _latest = entry.Message;
            _window?.AppendLog(entry.Message);
        }
        Render();
    }

    private async Task PollAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (_id is not { } id || State != ChildSessionState.Connected) continue;
                try
                {
                    var current = await Task.Run(() => ChildSessionRuntime.GetChildSessionId(), token);
                    if (State != ChildSessionState.Connected || id != _id) continue;
                    if (current != id || _host?.ConnectedState != 1)
                    {
                        Update(ChildSessionState.Faulted, "会话已变化，请重新连接");
                        continue;
                    }
                    if (Settings.WatchModeEnabled) _host.SetWatchMode(true);
                    ApplyAudioMute();
                    var response = await ChildSessionControlClient.SendAsync(id,
                        new("get_state", LastLogSequence: _sequence), token, 400);
                    if (id == _id && State == ChildSessionState.Connected) Apply(response.Succeeded ? response : null);
                }
                catch (Exception) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (_snapshot != null) Log.Warning(ex, "分身助手心跳中断");
                    Apply(null);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void ReleasePointer() => _dispatcher.BeginInvoke(DispatcherPriority.Send, () => _window?.Unlock());

    public async Task BroadcastStopAsync()
    {
        if (ChildSessionRuntime.GetChildSessionId(true) is not { } id) return;
        var result = await ChildSessionControlClient.SendAsync(id, new("stop_all"), _lifetime.Token);
        if (!result.Succeeded) throw new InvalidOperationException(result.Error);
    }

    public async Task LogoffAsync()
    {
        uint? expected = _id ?? ChildSessionRuntime.GetChildSessionId(true);
        _attempt?.Cancel();
        await _operations.WaitAsync(_lifetime.Token);
        try
        {
            Update(ChildSessionState.Disconnecting);
            if (expected is { } id && ChildSessionRuntime.GetChildSessionId(true) != null)
            {
                ChildSessionRuntime.Verify(id, true);
                try
                {
                    var result = await ChildSessionControlClient.SendAsync(id, new("shutdown"), _lifetime.Token);
                    if (!result.Succeeded) throw new InvalidOperationException(result.Error);
                    await WaitForAssistantExitAsync(id, result.ProcessId);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
                {
                    Log.Warning(ex, "分身助手未响应退出请求，将继续注销会话");
                }
                await ChildSessionRuntime.LogoffAndWaitAsync(id);
            }
            Disconnect();
            _id = null;
            _snapshot = null;
            Update(ChildSessionState.Stopped);
            _window?.Hide();
        }
        catch (Exception ex)
        {
            Update(ChildSessionState.Faulted, ex.Message);
            throw;
        }
        finally { _operations.Release(); }
    }

    private async Task WaitForAssistantExitAsync(uint id, int pid)
    {
        try
        {
            using var child = System.Diagnostics.Process.GetProcessById(pid);
            if (child.SessionId != id) return;
            int budget = Math.Clamp(_config.Config.General.ShutdownBudgetMs, 100, 30000);
            await child.WaitForExitAsync(_lifetime.Token).WaitAsync(TimeSpan.FromMilliseconds(budget + 500));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Log.Debug(ex, "分身助手已退出");
        }
    }

    public async Task<bool> ConfirmExitAsync(Window owner)
    {
        try
        {
            if (_window == null || ChildSessionRuntime.GetChildSessionId(true) == null) return true;
            var decision = MessageBox.Show(owner,
                "是否停止任务并注销桌面分身？\n是：停止任务并注销。\n否：隐藏监控并最小化主窗口，保留后台连接和 F12 急停。", "桌面分身",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (decision == MessageBoxResult.Cancel) return false;
            if (decision == MessageBoxResult.No)
            {
                _window.Hide();
                owner.WindowState = WindowState.Minimized;
                return false;
            }
            await LogoffAsync();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, "分身注销失败");
            return false;
        }
    }

    private void Disconnect()
    {
        _window?.Unlock();
        ChildSessionAudioMute.SetCurrentProcessMuted(false);
        if (_host == null) return;
        _host.DiagnosticEvent -= OnDiagnostic;
        try { _host.Disconnect(); }
        catch (Exception ex) { Log.Warning(ex, "断开分身连接失败"); }
        _window?.Attach(null);
        _host.Dispose();
        _host = null;
    }

    public void RequestStop()
    {
        _lifetime.Cancel();
        _dispatcher.BeginInvoke(DispatcherPriority.Send, async () =>
        {
            try
            {
                if (_poll != null) await _poll;
                Disconnect();
                _window?.CloseMonitor();
                _closed.TrySetResult();
            }
            catch (Exception ex) { _closed.TrySetException(ex); }
        });
    }
}
