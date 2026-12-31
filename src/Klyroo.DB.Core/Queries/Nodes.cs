using System.Numerics;

namespace Klyroo.DB;

/// <summary>
/// One committed change of the database: the rows that changed, per collection, and the parameters that changed. Every view evaluates its own tree of nodes once per tick, so a view
/// never shows a state where one side of a join has moved and the other has not.
/// </summary>
internal sealed class Tick
{
    private readonly Dictionary<IEngineInput, object> _changes = [];

    private Tick(bool isInitial) => IsInitial = isInitial;

    public Tick() { }

    /// <summary>The tick of a new view: every row of every collection is an insert.</summary>
    public static Tick Initial { get; } = new(isInitial: true);

    public bool IsInitial { get; }

    public bool Touches(IReadOnlyList<IEngineInput> sources)
    {
        foreach (var source in sources)
        {
            if (_changes.ContainsKey(source))
                return true;
        }
        return false;
    }

    public bool Contains(IEngineInput input) => _changes.ContainsKey(input);

    public void Set(IEngineInput parameter) => _changes[parameter] = parameter;

    public void Set<T>(IEngineCollection collection, List<Delta<T>> changes) => _changes[collection] = changes;

    public IReadOnlyList<Delta<T>> Get<T>(IEngineCollection collection) =>
        _changes.TryGetValue(collection, out var changes) ? (List<Delta<T>>)changes : [];
}

/// <summary>
/// An operator of a query. A node holds the rows it last sent, so a delete or an update always names the row the next node knows, even when a lambda
/// is not pure.
/// </summary>
internal abstract class Node<T>
{
    public abstract IReadOnlyList<Delta<T>> Evaluate(Tick tick);
}

/// <summary>Collects the changes of an operator that can touch the same row several times in a tick, and keeps the net effect.</summary>
internal sealed class Output<T>
{
    private readonly Dictionary<object, Row<T>> _rows = [];
    private readonly Dictionary<object, Row<T>?> _before = [];

    public void Set(Row<T> row)
    {
        _before.TryAdd(row.Key, _rows.GetValueOrDefault(row.Key));
        _rows[row.Key] = row;
    }

    public void Remove(object key)
    {
        if (_rows.Remove(key, out var row))
            _before.TryAdd(key, row);
    }

    public IReadOnlyList<Delta<T>> Flush()
    {
        if (_before.Count == 0)
            return [];
        var changes = new List<Delta<T>>(_before.Count);
        foreach (var (key, before) in _before)
        {
            var after = _rows.GetValueOrDefault(key);
            if (before is null && after is null)
                continue;
            if (before is not null && after is not null && before.IsSameAs(after))
            {
                _rows[key] = before;
                continue;
            }
            changes.Add(new(before, after));
        }
        _before.Clear();
        return changes;
    }
}

internal sealed class SourceNode<T>(IEngineCollection<T> collection) : Node<T>
{
    public override IReadOnlyList<Delta<T>> Evaluate(Tick tick) => tick.IsInitial ? collection.AllRows() : tick.Get<T>(collection);
}

internal sealed class WhereNode<T>(Node<T> input, Func<T, bool> predicate) : Node<T>
{
    private readonly HashSet<object> _passing = [];

    public override IReadOnlyList<Delta<T>> Evaluate(Tick tick)
    {
        var changes = input.Evaluate(tick);
        if (changes.Count == 0)
            return changes;
        var result = new List<Delta<T>>(changes.Count);
        foreach (var (old, @new) in changes)
        {
            var key = (old ?? @new)!.Key;
            var before = _passing.Contains(key);
            var after = @new is not null && predicate(@new.Value);
            if (after && !before)
                _passing.Add(key);
            else if (before && !after)
                _passing.Remove(key);
            if (before || after)
                result.Add(new(before ? old : null, after ? @new : null));
        }
        return result;
    }
}

/// <summary>A <c>where</c> that depends on a parameter. It keeps every row of its input, to choose again among them when the parameter changes.</summary>
internal sealed class WhereNode<T, TValue>(Node<T> input, LiveParameter<TValue> parameter, Func<T, TValue, bool> predicate) : Node<T>
{
    private readonly Dictionary<object, Row<T>> _rows = [];
    private readonly Output<T> _output = new();

    public override IReadOnlyList<Delta<T>> Evaluate(Tick tick)
    {
        var changes = input.Evaluate(tick);
        var all = tick.Contains(parameter);
        if (changes.Count == 0 && !all)
            return changes;
        var value = parameter.Value;
        foreach (var (old, @new) in changes)
        {
            if (@new is null)
            {
                _rows.Remove(old!.Key);
                _output.Remove(old.Key);
                continue;
            }
            _rows[@new.Key] = @new;
            if (!all)
                Choose(@new);
        }
        if (all)
        {
            foreach (var row in _rows.Values)
                Choose(row);
        }
        return _output.Flush();

        void Choose(Row<T> row)
        {
            if (predicate(row.Value, value))
                _output.Set(row);
            else
                _output.Remove(row.Key);
        }
    }
}

/// <summary>One row in, one row out: <c>select</c> and <c>orderby</c>.</summary>
internal sealed class MapNode<TIn, TOut>(Node<TIn> input, Func<Row<TIn>, Row<TOut>> map) : Node<TOut>
{
    private readonly Output<TOut> _output = new();

    public override IReadOnlyList<Delta<TOut>> Evaluate(Tick tick)
    {
        foreach (var (old, @new) in input.Evaluate(tick))
        {
            if (@new is null)
                _output.Remove(old!.Key);
            else
                _output.Set(map(@new));
        }
        return _output.Flush();
    }
}

/// <summary>The identity of a row in two queries that follow each other: the same row can be in both.</summary>
internal sealed record SideKey(bool IsSecond, object Key);

/// <summary><c>Concat</c>.</summary>
internal sealed class ConcatNode<T>(Node<T> first, Node<T> second) : Node<T>
{
    // A row that goes away is named by the one that was sent.
    private readonly Output<T> _output = new();

    public override IReadOnlyList<Delta<T>> Evaluate(Tick tick)
    {
        Apply(first.Evaluate(tick), isSecond: false);
        Apply(second.Evaluate(tick), isSecond: true);
        return _output.Flush();
    }

    private void Apply(IReadOnlyList<Delta<T>> changes, bool isSecond)
    {
        foreach (var (old, @new) in changes)
        {
            if (@new is null)
                _output.Remove(new SideKey(isSecond, old!.Key));
            else
                _output.Set(new(new SideKey(isSecond, @new.Key), @new.Value, new SideSortKey(isSecond, @new.Sort), new(new Position(isSecond ? 1 : 0), @new.Position)));
        }
    }
}

/// <summary><c>SelectMany</c>: the elements of a list that each row holds. An element is known by its row and its index.</summary>
internal sealed class SelectManyNode<T, TElement, TResult>(Node<T> input, Func<T, IEnumerable<TElement>> elements, Func<T, TElement, TResult> select) : Node<TResult>
{
    private readonly Dictionary<object, int> _counts = [];
    private readonly Output<TResult> _output = new();

    public override IReadOnlyList<Delta<TResult>> Evaluate(Tick tick)
    {
        foreach (var (old, @new) in input.Evaluate(tick))
        {
            var key = (old ?? @new)!.Key;
            _counts.Remove(key, out var before);
            var count = 0;
            if (@new is not null)
            {
                foreach (var element in elements(@new.Value))
                {
                    _output.Set(new(new PairKey(key, count), select(@new.Value, element), @new.Sort, new(@new.Position, new Position(count))));
                    count++;
                }
                _counts[key] = count;
            }
            for (var index = count; index < before; index++)
                _output.Remove(new PairKey(key, index));
        }
        return _output.Flush();
    }
}

/// <summary>The rows of one side of a join, by row and by join value. A null join value matches nothing, as in SQL and in LINQ.</summary>
internal sealed class JoinSide<T, TKey>(Func<T, TKey> keySelector)
{
    private readonly Dictionary<object, (Row<T> Row, TKey Key)> _rows = [];
    private readonly Dictionary<Boxed<TKey>, Dictionary<object, Row<T>>> _index = [];

    public IReadOnlyCollection<Row<T>> Matching(TKey key) =>
        key is not null && _index.TryGetValue(new(key), out var rows) ? rows.Values : [];

    public Row<T>? Find(object rowKey) => _rows.TryGetValue(rowKey, out var entry) ? entry.Row : null;

    public TKey KeyOf(object rowKey) => _rows[rowKey].Key;

    public TKey Add(Row<T> row)
    {
        var key = keySelector(row.Value);
        _rows[row.Key] = (row, key);
        if (key is not null)
        {
            if (!_index.TryGetValue(new(key), out var rows))
                _index[new(key)] = rows = [];
            rows[row.Key] = row;
        }
        return key;
    }

    public TKey Remove(object rowKey)
    {
        _rows.Remove(rowKey, out var entry);
        if (entry.Key is not null && _index.TryGetValue(new(entry.Key), out var rows) && rows.Remove(rowKey) && rows.Count == 0)
            _index.Remove(new(entry.Key));
        return entry.Key;
    }
}

/// <summary>A value used as a dictionary key or a row key: it can hold null, and does not collide with the key of a collection.</summary>
internal readonly record struct Boxed<T>(T Value);

/// <summary>The identity of a joined row.</summary>
internal sealed record PairKey(object Left, object? Right);

internal sealed class JoinNode<TLeft, TRight, TKey, TResult>(
    Node<TLeft> left, Node<TRight> right,
    Func<TLeft, TKey> leftKey, Func<TRight, TKey> rightKey,
    Func<TLeft, TRight?, TResult> select, bool keepUnmatched) : Node<TResult>
{
    private readonly JoinSide<TLeft, TKey> _left = new(leftKey);
    private readonly JoinSide<TRight, TKey> _right = new(rightKey);
    private readonly Output<TResult> _output = new();

    public override IReadOnlyList<Delta<TResult>> Evaluate(Tick tick)
    {
        var leftChanges = left.Evaluate(tick);
        var rightChanges = right.Evaluate(tick);

        foreach (var (old, @new) in leftChanges)
        {
            if (old is not null)
            {
                foreach (var match in _right.Matching(_left.Remove(old.Key)))
                    _output.Remove(new PairKey(old.Key, match.Key));
                if (keepUnmatched)
                    _output.Remove(new PairKey(old.Key, null));
            }
            if (@new is not null)
            {
                var matches = _right.Matching(_left.Add(@new));
                foreach (var match in matches)
                    Emit(@new, match);
                if (keepUnmatched && matches.Count == 0)
                    Emit(@new, null);
            }
        }

        foreach (var (old, @new) in rightChanges)
        {
            if (old is not null)
            {
                var key = _right.Remove(old.Key);
                var alone = keepUnmatched && _right.Matching(key).Count == 0;
                foreach (var match in _left.Matching(key))
                {
                    _output.Remove(new PairKey(match.Key, old.Key));
                    if (alone)
                        Emit(match, null);
                }
            }
            if (@new is not null)
            {
                foreach (var match in _left.Matching(_right.Add(@new)))
                {
                    if (keepUnmatched)
                        _output.Remove(new PairKey(match.Key, null));
                    Emit(match, @new);
                }
            }
        }
        return _output.Flush();
    }

    private void Emit(Row<TLeft> leftRow, Row<TRight>? rightRow) =>
        _output.Set(new(
            new PairKey(leftRow.Key, rightRow?.Key),
            select(leftRow.Value, rightRow is null ? default : rightRow.Value),
            leftRow.Sort,
            new(leftRow.Position, rightRow?.Position)));
}

/// <summary><c>join … into</c>: one row per left row, with the list of its matches.</summary>
internal sealed class GroupJoinNode<TLeft, TRight, TKey, TResult>(
    Node<TLeft> left, Node<TRight> right,
    Func<TLeft, TKey> leftKey, Func<TRight, TKey> rightKey,
    Func<TLeft, IReadOnlyList<TRight>, TResult> select) : Node<TResult>
{
    private readonly JoinSide<TLeft, TKey> _left = new(leftKey);
    private readonly JoinSide<TRight, TKey> _right = new(rightKey);
    private readonly Output<TResult> _output = new();

    public override IReadOnlyList<Delta<TResult>> Evaluate(Tick tick)
    {
        var stale = new HashSet<object>();
        foreach (var (old, @new) in left.Evaluate(tick))
        {
            if (old is not null)
                _left.Remove(old.Key);
            if (@new is not null)
                _left.Add(@new);
            stale.Add((old ?? @new)!.Key);
        }
        foreach (var (old, @new) in right.Evaluate(tick))
        {
            if (old is not null)
                MarkMatches(_right.Remove(old.Key));
            if (@new is not null)
                MarkMatches(_right.Add(@new));
        }

        foreach (var key in stale)
        {
            if (_left.Find(key) is not { } row)
            {
                _output.Remove(key);
                continue;
            }
            Row<TRight>[] matches = [.. _right.Matching(_left.KeyOf(key))];
            Array.Sort(matches, RowOrder<TRight>.Instance);
            _output.Set(new(key, select(row.Value, Array.AsReadOnly(Array.ConvertAll(matches, m => m.Value))), row.Sort, row.Position));
        }
        return _output.Flush();

        void MarkMatches(TKey key)
        {
            foreach (var match in _left.Matching(key))
                stale.Add(match.Key);
        }
    }
}

/// <summary>Rows that share a value, in the order of the query. The base of <c>group by</c> and <c>Distinct</c>.</summary>
internal sealed class GroupNode<T, TKey, TResult>(
    Node<T> input, Func<T, TKey> keySelector, Func<TKey, SortedRows<T>, Position, Row<TResult>> build) : Node<TResult>
{
    private sealed class Bucket(Position position)
    {
        public Position Position { get; } = position;

        public SortedRows<T> Rows { get; } = new();

        public List<Delta<T>> Changes { get; } = [];
    }

    private readonly Dictionary<object, Boxed<TKey>> _keys = [];
    private readonly Dictionary<Boxed<TKey>, Bucket> _buckets = [];
    private readonly Output<TResult> _output = new();
    private long _sequence;

    public override IReadOnlyList<Delta<TResult>> Evaluate(Tick tick)
    {
        var stale = new HashSet<Boxed<TKey>>();
        foreach (var (old, @new) in input.Evaluate(tick))
        {
            Boxed<TKey>? before = null, after = null;
            if (old is not null && _keys.Remove(old.Key, out var previous))
                before = previous;
            if (@new is not null)
                _keys[@new.Key] = (after = new(keySelector(@new.Value))).Value;

            if (before is { } same && after is { } group && EqualityComparer<Boxed<TKey>>.Default.Equals(same, group))
            {
                Change(group, new(old, @new));
                continue;
            }
            if (before is { } left)
                Change(left, new(old, null));
            if (after is { } joined)
                Change(joined, new(null, @new));
        }

        foreach (var key in stale)
        {
            var bucket = _buckets[key];
            bucket.Rows.Apply(bucket.Changes);
            bucket.Changes.Clear();
            if (bucket.Rows.Count == 0)
            {
                _buckets.Remove(key);
                _output.Remove(key);
            }
            else
            {
                _output.Set(build(key.Value, bucket.Rows, bucket.Position));
            }
        }
        return _output.Flush();

        void Change(Boxed<TKey> key, Delta<T> change)
        {
            if (!_buckets.TryGetValue(key, out var bucket))
                _buckets[key] = bucket = new(new(++_sequence));
            bucket.Changes.Add(change);
            stale.Add(key);
        }
    }
}

/// <summary><c>Skip</c> and <c>Take</c>. The two numbers can come from a parameter.</summary>
internal sealed class WindowNode<T>(Node<T> input, Func<int> skip, Func<int>? take) : Node<T>
{
    private readonly SortedRows<T> _rows = new();
    private Row<T>[] _window = [];
    private (int Skip, int? Take) _bounds;

    public override IReadOnlyList<Delta<T>> Evaluate(Tick tick)
    {
        var changes = input.Evaluate(tick);
        var bounds = (skip(), take?.Invoke());
        if (changes.Count == 0 && bounds == _bounds)
            return changes;
        _bounds = bounds;
        _rows.Apply(changes);
        var before = _window;
        _window = _rows.Slice(bounds.Item1, bounds.Item2);

        var gone = new Dictionary<object, Row<T>>(before.Length);
        foreach (var row in before)
            gone.Add(row.Key, row);
        var result = new List<Delta<T>>();
        foreach (var row in _window)
        {
            gone.Remove(row.Key, out var old);
            if (!ReferenceEquals(old, row))
                result.Add(new(old, row));
        }
        foreach (var row in gone.Values)
            result.Add(new(row, null));
        return result;
    }
}

/// <summary>One value computed from the changes of the rows. Its result is always one row, also when the input has none.</summary>
internal sealed class ScalarNode<T, TResult>(Node<T> input, Func<IReadOnlyList<Delta<T>>, TResult> compute) : Node<TResult>
{
    private static readonly Position _position = new(0);

    private Row<TResult>? _row;

    public override IReadOnlyList<Delta<TResult>> Evaluate(Tick tick)
    {
        var changes = input.Evaluate(tick);
        if (changes.Count == 0 && _row is not null)
            return [];
        var before = _row;
        var after = new Row<TResult>(this, compute(changes), null, _position);
        if (before is not null && before.IsSameAs(after))
            return [];
        _row = after;
        return [new(before, after)];
    }
}

/// <summary>A sum, with the value that each row last gave: a row that goes away takes away what it had brought.</summary>
internal sealed class Sum<T, TValue>(Func<T, TValue> selector) where TValue : INumberBase<TValue>
{
    // To subtract what was added gives the same total with integers only: a double drifts and never forgets a NaN, and a decimal keeps the zeros of 1.10 - 1.10.
    // With the others, the kept values are added again.
    private static readonly bool _isExact = TValue.Zero is int or long or short or sbyte or byte or uint or ulong or ushort or nint or nuint or BigInteger or Int128 or UInt128;

    private readonly Dictionary<object, TValue> _values = [];
    private TValue _total = TValue.Zero;

    public TValue Apply(IReadOnlyList<Delta<T>> changes)
    {
        foreach (var (old, _) in changes)
        {
            if (old is not null && _values.Remove(old.Key, out var value) && _isExact)
                _total = checked(_total - value);
        }
        foreach (var (_, @new) in changes)
        {
            if (@new is null)
                continue;
            var value = selector(@new.Value);
            _values.Add(@new.Key, value);
            if (_isExact)
                _total = checked(_total + value);
        }
        if (_isExact)
            return _total;
        var total = TValue.Zero;
        foreach (var value in _values.Values)
            total = checked(total + value);
        return total;
    }
}
