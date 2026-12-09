using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace BetterPetitPlanet.Core.Helper;

/// <summary>
/// 支持批量替换/追加且仅触发单次 CollectionChanged(Reset) 通知的可观察集合，
/// 用于消除百科列表筛选与清空时的 UI 线程逐项重建开销。
/// </summary>
public class RangeObservableCollection<T> : ObservableCollection<T>
{
    private bool _suppressNotification;

    public RangeObservableCollection()
    {
    }

    public RangeObservableCollection(IEnumerable<T> collection)
        : base(collection)
    {
    }

    /// <summary>
    /// 清空现有元素并批量填充新元素，仅触发一次 Reset 通知。
    /// </summary>
    public void ReplaceRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        CheckReentrancy();
        _suppressNotification = true;
        try
        {
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(item);
            }
        }
        finally
        {
            _suppressNotification = false;
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>
    /// 批量追加元素，仅触发一次 Reset 通知。
    /// </summary>
    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        CheckReentrancy();
        _suppressNotification = true;
        bool added = false;
        try
        {
            foreach (var item in items)
            {
                Items.Add(item);
                added = true;
            }
        }
        finally
        {
            _suppressNotification = false;
        }

        if (!added) return;
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (!_suppressNotification)
        {
            base.OnCollectionChanged(e);
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_suppressNotification)
        {
            base.OnPropertyChanged(e);
        }
    }
}

/// <summary>
/// 虚拟化卡片网格的行分组包装对象：配合 VirtualizingStackPanel + UniformGrid(Rows=1) 实现稳定回收复用。
/// </summary>
public sealed class CardRow<T>
{
    public IReadOnlyList<T> Items { get; }
    public int ColumnCount { get; }

    public CardRow(IReadOnlyList<T> items, int columnCount)
    {
        Items = items;
        ColumnCount = Math.Max(1, columnCount);
    }

    public static List<CardRow<T>> BuildRows(IReadOnlyList<T> source, int columnCount)
    {
        int cols = Math.Max(1, columnCount);
        int count = source.Count;
        var rows = new List<CardRow<T>>((count + cols - 1) / cols);
        for (int i = 0; i < count; i += cols)
        {
            int len = Math.Min(cols, count - i);
            var slice = new T[len];
            for (int j = 0; j < len; j++)
            {
                slice[j] = source[i + j];
            }
            rows.Add(new CardRow<T>(slice, cols));
        }
        return rows;
    }

    public static int ComputeColumns(double availableWidth, double minItemWidth, double horizontalGap, int maxColumns)
    {
        if (double.IsNaN(availableWidth) || double.IsInfinity(availableWidth) || availableWidth <= 0)
        {
            return Math.Clamp(3, 1, Math.Max(1, maxColumns));
        }

        double minW = Math.Max(60, minItemWidth);
        double hGap = Math.Max(0, horizontalGap);
        int maxCols = Math.Max(1, maxColumns);
        int cols = (int)Math.Floor((availableWidth + hGap) / (minW + hGap));
        return Math.Clamp(cols, 1, maxCols);
    }
}
