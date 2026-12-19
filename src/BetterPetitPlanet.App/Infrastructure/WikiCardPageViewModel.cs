using Microsoft.Extensions.DependencyInjection;

namespace BetterPetitPlanet.App.Infrastructure;

public sealed record WikiCard<T>(T Value, string Title, string? Subtitle, string? ImageURL);

internal interface ICardViewport
{
    void SetViewportWidth(double width);
}

public abstract partial class WikiCardPageViewModel<T>(UILocalization text, AppLifetime lifetime,
    IServiceScopeFactory scopes, TimeProvider clock) : PageViewModel(text, lifetime), ICardViewport
{
    private CancellationToken _visitToken;
    private CancellationTokenSource? _searchDelay;
    private CancellationTokenSource? _detailRequest;
    private int _columns = 2;
    private IReadOnlyList<WikiCard<T>> _visible = [];

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private WikiCard<T>? _selectedCard;
    public RangeObservableCollection<CardRow<WikiCard<T>>> Rows { get; } = [];
    public bool IsEmpty => _visible.Count == 0;
    public bool HasSelection => SelectedCard is not null;
    public string ResultCount => Text.Get("UI.Wiki.Results", ("count", _visible.Count));

    partial void OnSearchChanged(string value) => QueueFilter();

    partial void OnSelectedCardChanged(WikiCard<T>? value) => OnPropertyChanged(nameof(HasSelection));

    protected override Task OnVisitAsync(CancellationToken token)
    {
        _visitToken = token;
        return LoadAsync(false, token);
    }

    protected override void OnLeave()
    {
        _visitToken = new CancellationToken(canceled: true);
        _searchDelay?.Cancel();
        _detailRequest?.Cancel();
    }

    [RelayCommand]
    private Task ReloadAsync(CancellationToken token) => LoadAsync(true, token);

    protected Task LoadAsync(bool force, CancellationToken token) => RunAsync(async stop =>
    {
        await FetchAsync(force, stop);
        stop.ThrowIfCancellationRequested();
        Filter();
        SetStatus(IsEmpty ? "UI.Wiki.Empty" : null);
    }, "UI.Wiki.LoadFailed", token);

    protected abstract Task FetchAsync(bool force, CancellationToken token);
    protected abstract IEnumerable<WikiCard<T>> ApplyFilter(string search);
    protected virtual Task OpenDetailsAsync(WikiCard<T> card, CancellationToken token) => Task.CompletedTask;

    protected async Task<TResult> UseServiceAsync<TService, TResult>(Func<TService, Task<TResult>> action) where TService : notnull
    {
        await using var scope = scopes.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    protected void Filter()
    {
        _visible = ApplyFilter(Search.Trim()).ToArray();
        RebuildRows();
        OnPropertiesChanged(nameof(ResultCount), nameof(IsEmpty));
    }

    internal Task SettleSearchAsync { get; private set; } = Task.CompletedTask;

    protected void QueueFilter()
    {
        _searchDelay?.Cancel();
        var delay = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token, _visitToken);
        _searchDelay = delay;
        SettleSearchAsync = Lifetime.TrackAsync(FilterAfterDelayAsync(delay));
    }

    private async Task FilterAfterDelayAsync(CancellationTokenSource delay)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(180), clock, delay.Token);
            delay.Token.ThrowIfCancellationRequested();
            Filter();
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        catch (Exception error) { ReportFailure("UI.Wiki.LoadFailed", error); }
        finally
        {
            if (ReferenceEquals(_searchDelay, delay))
                _searchDelay = null;
            delay.Dispose();
        }
    }

    [RelayCommand]
    private void SelectCard(WikiCard<T>? card)
    {
        _detailRequest?.Cancel();
        SelectedCard = card;
        if (card is null)
            return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token, _visitToken);
        _detailRequest = request;
        _ = Lifetime.TrackAsync(LoadDetailsAsync(card, request));
    }

    private async Task LoadDetailsAsync(WikiCard<T> card, CancellationTokenSource request)
    {
        try { await OpenDetailsAsync(card, request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { ReportFailure("UI.Wiki.DetailFailed", error); }
        finally
        {
            if (ReferenceEquals(_detailRequest, request))
                _detailRequest = null;
            request.Dispose();
        }
    }

    protected void ClearSelection() => SelectCard(null);

    void ICardViewport.SetViewportWidth(double width)
    {
        int columns = CardRow<WikiCard<T>>.ColumnsForWidth(width);
        if (_columns != columns)
        {
            _columns = columns;
            RebuildRows();
        }
    }

    private void RebuildRows() => Rows.ReplaceRange(CardRow<WikiCard<T>>.BuildRows(_visible, _columns));

    protected bool Matches(string search, params string?[] values) =>
        search.Length == 0 || values.Any(value => value is not null &&
            Text.Culture.CompareInfo.IndexOf(value, search, System.Globalization.CompareOptions.IgnoreCase |
                System.Globalization.CompareOptions.IgnoreNonSpace) >= 0);

    protected override void RefreshText()
    {
        base.RefreshText();
        Filter();
    }
}
