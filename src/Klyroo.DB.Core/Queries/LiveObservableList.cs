using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Klyroo.DB;

/// <summary>
/// The rows of a <see cref="LiveView{T}"/> as an observable list, to bind to a <c>CollectionView</c> of .NET MAUI or an <c>ItemsControl</c> of WPF. Rows are
/// inserted, moved, replaced and removed one by one, so the control keeps its scroll position and its animations; a change of most of the list is one reset.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
public sealed class LiveObservableList<T> : ReadOnlyObservableCollection<T>, IDisposable
{
    /// <summary>Beyond this number of events, a reset is cheaper for the control.</summary>
    private const int MaxEvents = 200;

    private readonly LiveView<T> _view;
    private readonly SynchronizationContext? _context;
    private readonly BulkCollection _items;
    private readonly List<Row<T>> _rows;
    private int _posted;
    private volatile bool _disposed;

    internal LiveObservableList(LiveView<T> view, SynchronizationContext? context) : this(view, context, new(), [.. view.CurrentRows()]) { }

    private LiveObservableList(LiveView<T> view, SynchronizationContext? context, BulkCollection items, List<Row<T>> rows) : base(items)
    {
        (_view, _context, _items, _rows) = (view, context, items, rows);
        _items.Reset(rows);
        _view.Changed += OnChanged;
        // A change may have come between the first read and the subscription.
        OnChanged(this, null);
    }

    /// <summary>Stops the updates. The list keeps its last content.</summary>
    public void Dispose()
    {
        _disposed = true;
        _view.Changed -= OnChanged;
    }

    private void OnChanged(object? sender, EventArgs? e)
    {
        // Several changes that arrive before the interface is free make one update.
        if (Interlocked.Exchange(ref _posted, 1) == 1)
            return;
        if (_context is null)
            Update();
        else
            _context.Post(static list => ((LiveObservableList<T>)list!).Update(), this);
    }

    private void Update()
    {
        Interlocked.Exchange(ref _posted, 0);
        if (_disposed)
            return;
        var next = _view.CurrentRows();
        if (!TryUpdateByRow(next))
        {
            _rows.Clear();
            _rows.AddRange(next);
            _items.Reset(next);
        }
    }

    private bool TryUpdateByRow(Row<T>[] next)
    {
        var kept = next.Select(row => row.Key).ToHashSet();
        var removed = _rows.Count(row => !kept.Contains(row.Key));
        var added = next.Length - (_rows.Count - removed);
        if (removed + added > MaxEvents)
            return false;

        for (var i = _rows.Count - 1; removed > 0; i--)
        {
            if (kept.Contains(_rows[i].Key))
                continue;
            _rows.RemoveAt(i);
            _items.RemoveAt(i);
            removed--;
        }
        var present = _rows.Select(row => row.Key).ToHashSet();
        var moves = 0;
        for (var i = 0; i < next.Length; i++)
        {
            var row = next[i];
            if (!present.Contains(row.Key))
            {
                _rows.Insert(i, row);
                _items.Insert(i, row.Value);
                continue;
            }
            if (!_rows[i].Key.Equals(row.Key))
            {
                if (++moves > MaxEvents)
                    return false;
                // A row that went down leaves its place to the next one: moving it alone is one event instead of one per row it passed.
                var from = _rows.FindIndex(i, r => r.Key.Equals(row.Key));
                var isNext = from == i + 1;
                var to = isNext ? Array.FindIndex(next, i, r => r.Key.Equals(_rows[i].Key)) : i;
                if (isNext)
                    from = i;
                to = Math.Min(to, _rows.Count - 1);
                var moved = _rows[from];
                _rows.RemoveAt(from);
                _rows.Insert(to, moved);
                _items.Move(from, to);
            }
            if (!ReferenceEquals(_rows[i], row))
            {
                var same = EqualityComparer<T>.Default.Equals(_rows[i].Value, row.Value);
                _rows[i] = row;
                if (!same)
                    _items[i] = row.Value;
            }
        }
        return true;
    }

    private sealed class BulkCollection : ObservableCollection<T>
    {
        public void Reset(IReadOnlyCollection<Row<T>> rows)
        {
            Items.Clear();
            foreach (var row in rows)
                Items.Add(row.Value);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
        }
    }
}
