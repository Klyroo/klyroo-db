using System.Runtime.InteropServices;

namespace Klyroo.DB;

/// <summary>Rows kept in order. A small change moves a few rows, a large one is merged in one pass.</summary>
internal sealed class SortedRows<T>
{
    private const int BulkThreshold = 32;

    private List<Row<T>> _rows = [];

    public int Count => _rows.Count;

    public Row<T> this[int index] => _rows[index];

    public Row<T>[] ToArray() => [.. _rows];

    public Row<T>[] Slice(int skip, int? take)
    {
        var start = Math.Min(skip, _rows.Count);
        var length = Math.Min(take ?? int.MaxValue, _rows.Count - start);
        return length == 0 ? [] : _rows.GetRange(start, length).ToArray();
    }

    public void Apply(IReadOnlyList<Delta<T>> changes)
    {
        if (changes.Count > BulkThreshold && changes.Count > _rows.Count / 16)
        {
            Merge(changes);
            return;
        }
        foreach (var (old, @new) in changes)
        {
            if (old is null)
            {
                Insert(@new!);
                continue;
            }
            var index = IndexOf(old);
            if (@new is not null && RowOrder<T>.Instance.Compare(old, @new) == 0)
            {
                _rows[index] = @new;
                continue;
            }
            if (@new is null)
                _rows.RemoveAt(index);
            else
                Move(index, @new);
        }
    }

    /// <summary>Replaces a row by one that goes elsewhere. Only the rows between the two places shift, instead of the end of the list twice.</summary>
    private void Move(int from, Row<T> row)
    {
        var to = _rows.BinarySearch(row, RowOrder<T>.Instance);
        if (to < 0)
            to = ~to;
        var rows = CollectionsMarshal.AsSpan(_rows);
        if (to > from)
        {
            // The place was found with the old row still in the list, before it.
            to--;
            rows[(from + 1)..(to + 1)].CopyTo(rows[from..]);
        }
        else
        {
            rows[to..from].CopyTo(rows[(to + 1)..]);
        }
        rows[to] = row;
    }

    private void Insert(Row<T> row)
    {
        // Most rows arrive at the end: a query without orderby always does.
        if (_rows.Count == 0 || RowOrder<T>.Instance.Compare(_rows[^1], row) < 0)
        {
            _rows.Add(row);
            return;
        }
        var index = _rows.BinarySearch(row, RowOrder<T>.Instance);
        _rows.Insert(index < 0 ? ~index : index, row);
    }

    private int IndexOf(Row<T> row)
    {
        var index = _rows.BinarySearch(row, RowOrder<T>.Instance);
        // The search only misses when a comparer is inconsistent, or a sort value was mutated in place.
        return index >= 0 && ReferenceEquals(_rows[index], row) ? index : _rows.FindIndex(r => ReferenceEquals(r, row));
    }

    private void Merge(IReadOnlyList<Delta<T>> changes)
    {
        var removed = new HashSet<Row<T>>(ReferenceEqualityComparer.Instance);
        var added = new List<Row<T>>(changes.Count);
        foreach (var (old, @new) in changes)
        {
            if (old is not null)
                removed.Add(old);
            if (@new is not null)
                added.Add(@new);
        }
        added.Sort(RowOrder<T>.Instance);

        var merged = new List<Row<T>>(Math.Max(0, _rows.Count - removed.Count) + added.Count);
        var next = 0;
        foreach (var row in _rows)
        {
            if (removed.Contains(row))
                continue;
            while (next < added.Count && RowOrder<T>.Instance.Compare(added[next], row) < 0)
                merged.Add(added[next++]);
            merged.Add(row);
        }
        for (; next < added.Count; next++)
            merged.Add(added[next]);
        _rows = merged;
    }
}
