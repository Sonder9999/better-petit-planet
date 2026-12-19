using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace BetterPetitPlanet.App.Infrastructure;

public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        T[] snapshot = items.ToArray();
        CheckReentrancy();
        Items.Clear();
        foreach (var item in snapshot)
            Items.Add(item);
        Publish();
    }

    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        T[] snapshot = items.ToArray();
        if (snapshot.Length == 0)
            return;
        CheckReentrancy();
        foreach (var item in snapshot)
            Items.Add(item);
        Publish();
    }

    private void Publish()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public sealed record CardRow<T>(IReadOnlyList<T> Items, int Columns)
{
    public static IEnumerable<CardRow<T>> BuildRows(IEnumerable<T> cards, int columns)
    {
        columns = Math.Max(1, columns);
        return cards.Chunk(columns).Select(items => new CardRow<T>(items, columns));
    }

    public static int ColumnsForWidth(double width) =>
        double.IsFinite(width) && width > 0 ? Math.Clamp((int)((width - 20) / 156), 1, 4) : 2;

    public static int ComputeColumns(double availableWidth, double minCardWidth, double gap = 10, int minColumns = 1, int maxColumns = 8)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0 || minCardWidth <= 0)
            return Math.Max(1, minColumns);
        int cols = (int)Math.Floor((availableWidth + gap) / (minCardWidth + gap));
        return Math.Clamp(cols, Math.Max(1, minColumns), Math.Max(minColumns, maxColumns));
    }
}
