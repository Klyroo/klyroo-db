namespace Klyroo.DB;

/// <summary>A row travelling through a query: its identity, its value and its place in the order.</summary>
internal sealed class Row<T>(object key, T value, SortKey? sort, Position position)
{
    public object Key { get; } = key;

    public T Value { get; } = value;

    public SortKey? Sort { get; } = sort;

    public Position Position { get; } = position;

    /// <summary>Whether a query that replaces this row with <paramref name="other"/> would change nothing.</summary>
    public bool IsSameAs(Row<T> other) =>
        ReferenceEquals(this, other)
        || (RowOrder<T>.Instance.Compare(this, other) == 0 && EqualityComparer<T>.Default.Equals(Value, other.Value));
}

/// <summary>The change of one row: an insert has no <c>Old</c>, a delete no <c>New</c>. Both have the same key.</summary>
internal readonly record struct Delta<T>(Row<T>? Old, Row<T>? New);

/// <summary>
/// Where a row stands among rows that compare equal: rows keep the order in which their collection received them, and the rows of a join follow the
/// left side, then the right one. It makes every order total, so a row is always found by binary search.
/// </summary>
internal sealed class Position : IComparable<Position>
{
    private readonly long _sequence;
    private readonly Position? _left;
    private readonly Position? _right;

    public Position(long sequence) => _sequence = sequence;

    public Position(Position left, Position? right) => (_left, _right) = (left, right);

    public int CompareTo(Position? other)
    {
        if (ReferenceEquals(this, other))
            return 0;
        if (other is null)
            return 1;
        if (_left is null || other._left is null)
            return _sequence.CompareTo(other._sequence);
        var left = _left.CompareTo(other._left);
        if (left != 0)
            return left;
        return _right is null ? (other._right is null ? 0 : -1) : _right.CompareTo(other._right);
    }
}

/// <summary>The value of an <c>orderby</c> for one row, chained to the value of the next <c>ThenBy</c>.</summary>
internal abstract class SortKey
{
    public abstract int CompareTo(SortKey other);
}

/// <inheritdoc/>
internal sealed class SortKey<TValue>(TValue value, IComparer<TValue> comparer, bool descending, SortKey? next) : SortKey
{
    private readonly TValue _value = value;
    private readonly SortKey? _next = next;

    public override int CompareTo(SortKey other)
    {
        var that = (SortKey<TValue>)other;
        // The operands are swapped rather than the result negated: a comparer may return int.MinValue.
        var result = descending ? comparer.Compare(that._value, _value) : comparer.Compare(_value, that._value);
        return result != 0 || _next is null ? result : _next.CompareTo(that._next!);
    }
}

/// <summary>The place of a row in two queries that follow each other: the rows of the first one come first, each side in its own order.</summary>
internal sealed class SideSortKey(bool isSecond, SortKey? inner) : SortKey
{
    private readonly bool _isSecond = isSecond;
    private readonly SortKey? _inner = inner;

    public override int CompareTo(SortKey other)
    {
        var that = (SideSortKey)other;
        var bySide = _isSecond.CompareTo(that._isSecond);
        // The rows of one side all have an order, or none has.
        return bySide != 0 || _inner is null ? bySide : _inner.CompareTo(that._inner!);
    }
}

/// <summary>The total order of the rows of a query: the sort keys, then the position.</summary>
internal sealed class RowOrder<T> : IComparer<Row<T>>
{
    public static RowOrder<T> Instance { get; } = new();

    public int Compare(Row<T>? x, Row<T>? y)
    {
        if (ReferenceEquals(x, y))
            return 0;
        var bySort = x!.Sort is { } sort && y!.Sort is { } other ? sort.CompareTo(other) : 0;
        return bySort != 0 ? bySort : x.Position.CompareTo(y!.Position);
    }
}
