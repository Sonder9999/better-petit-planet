using System.Diagnostics;
using System.Windows;

namespace BetterPetitPlanet.App.Infrastructure;

public abstract partial class PageViewModel : ObservableObject
{
    private CancellationTokenSource? _visit;
    private string? _statusKey;
    private (string Name, object? Value)[] _statusValues = [];

    protected PageViewModel(UILocalization text, AppLifetime lifetime)
    {
        Text = text;
        Lifetime = lifetime;
        WeakEventManager<UILocalization, EventArgs>.AddHandler(text, nameof(UILocalization.Changed), OnLocaleChanged);
    }

    protected UILocalization Text { get; }
    protected AppLifetime Lifetime { get; }
    [ObservableProperty] private bool _isBusy;
    public string StatusMessage => _statusKey is null ? "" : Text.Get(_statusKey, _statusValues);

    private void OnLocaleChanged(object? sender, EventArgs e) => RefreshText();

    public void OnNavigatedTo() => Visit();
    public void OnNavigatedFrom() => Leave();

    internal void Visit()
    {
        Leave();
        var visit = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        _visit = visit;
        _ = Lifetime.TrackAsync(RunVisitAsync(visit));
    }

    internal void Leave()
    {
        var visit = _visit;
        _visit = null;
        visit?.Cancel();
        OnLeave();
    }

    protected virtual Task OnVisitAsync(CancellationToken token) => Task.CompletedTask;
    protected virtual void OnLeave() { }
    protected virtual void RefreshText() => OnPropertyChanged(nameof(StatusMessage));

    protected void OnPropertiesChanged(params string[] names)
    {
        foreach (string name in names)
            OnPropertyChanged(name);
    }

    protected void SetStatus(string? key, params (string Name, object? Value)[] values)
    {
        _statusKey = key;
        _statusValues = values;
        OnPropertyChanged(nameof(StatusMessage));
    }

    protected bool TryChange(Action change, string failureKey = "UI.Error.Operation")
    {
        try { change(); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ReportFailure(failureKey, error);
            return false;
        }
    }

    protected Task RunAsync(Func<CancellationToken, Task> operation, string failureKey = "UI.Error.Operation",
        CancellationToken cancellationToken = default) =>
        Lifetime.Token.IsCancellationRequested || IsBusy ? Task.CompletedTask :
            Lifetime.TrackAsync(RunOperationAsync(operation, failureKey, cancellationToken));

    private async Task RunOperationAsync(Func<CancellationToken, Task> operation, string failureKey, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token, token);
        IsBusy = true;
        SetStatus(null);
        try { await operation(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { ReportFailure(failureKey, error); }
        finally { IsBusy = false; }
    }

    private async Task RunVisitAsync(CancellationTokenSource visit)
    {
        try { await OnVisitAsync(visit.Token); }
        catch (OperationCanceledException) when (visit.IsCancellationRequested) { }
        catch (Exception error) { ReportFailure("UI.Error.Operation", error); }
        finally
        {
            if (ReferenceEquals(_visit, visit))
                _visit = null;
            visit.Dispose();
        }
    }

    protected void ReportFailure(string key, Exception error)
    {
        Trace.TraceWarning("{0} ErrorType={1}", key, error.GetType().Name);
        SetStatus(key);
    }
}
