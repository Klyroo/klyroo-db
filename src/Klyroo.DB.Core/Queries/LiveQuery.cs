namespace Klyroo.DB;

/// <summary>
/// A query over the collections of a <see cref="LiveDb"/>, written with the LINQ operators or with the C# query syntax. A query is a description: it holds
/// no rows and costs nothing until <see cref="Observe"/> turns it into a <see cref="LiveView{T}"/>. It can be kept in a field, shared, and used as the
/// source of another query.
/// </summary>
/// <remarks>
/// The lambdas are compiled delegates, never expression trees, so a query runs under NativeAOT. They run again when a row changes, on any thread and
/// inside the lock of the database: keep them pure and fast. A variable they capture is read when a row changes, not when the variable does; to filter by
/// another value, observe another query.
/// </remarks>
/// <typeparam name="T">The type of the rows.</typeparam>
public abstract class LiveQuery<T>
{
    private protected LiveQuery(LiveDb db) => Db = db;

    /// <summary>The database the query reads.</summary>
    public LiveDb Db { get; }

    internal abstract IReadOnlyList<IEngineCollection> Sources { get; }

    /// <summary>Creates the operators of a new view.</summary>
    internal abstract Node<T> CreateNode();

    /// <summary>Starts the query. The view holds the current rows at once and follows every change until it is disposed.</summary>
    /// <remarks>Observing a collection starts its synchronization, which stops some time after the last view is disposed.</remarks>
    /// <returns>The running query. Dispose it.</returns>
    public LiveView<T> Observe() => Db.CreateView(this);

    /// <summary>Runs the query once on the rows that are loaded now, without following them and without starting a synchronization.</summary>
    /// <returns>The rows, in the order of the query.</returns>
    public IReadOnlyList<T> ToList() => Db.RunOnce(this);

    /// <summary>Keeps the rows that match a condition. After <c>GroupBy</c>, it is the <c>having</c> of SQL.</summary>
    /// <param name="predicate">The condition.</param>
    /// <returns>The query.</returns>
    public LiveQuery<T> Where(Func<T, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new Pipeline<T>(Db, Sources, () => new WhereNode<T>(CreateNode(), predicate));
    }

    /// <summary>Turns each row into another value. A change that gives an equal value goes no further, so a narrow record avoids useless renders.</summary>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="selector">Computes the value of a row.</param>
    /// <returns>The query, in the same order.</returns>
    public LiveQuery<TResult> Select<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new Pipeline<TResult>(Db, Sources, () =>
            new MapNode<T, TResult>(CreateNode(), row => new(row.Key, selector(row.Value), row.Sort, row.Position)));
    }

    /// <summary>Pairs each row with every row of another query that has the same key. A null key matches nothing.</summary>
    /// <typeparam name="TInner">The type of the rows of the other query.</typeparam>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="inner">The other query, of the same database.</param>
    /// <param name="outerKeySelector">The key of a row of this query.</param>
    /// <param name="innerKeySelector">The key of a row of the other query.</param>
    /// <param name="resultSelector">Computes the result of a pair.</param>
    /// <returns>The query, in the order of this one.</returns>
    /// <exception cref="ArgumentException"><paramref name="inner"/> belongs to another database.</exception>
    public LiveQuery<TResult> Join<TInner, TKey, TResult>(
        LiveQuery<TInner> inner, Func<T, TKey> outerKeySelector, Func<TInner, TKey> innerKeySelector, Func<T, TInner, TResult> resultSelector)
    {
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new Pipeline<TResult>(Db, SourcesWith(inner), () => new JoinNode<T, TInner, TKey, TResult>(
            CreateNode(), inner.CreateNode(), outerKeySelector, innerKeySelector, (l, r) => resultSelector(l, r!), keepUnmatched: false));
    }

    /// <summary>Like <see cref="Join"/>, and keeps the rows that match nothing: the result selector then receives the default value.</summary>
    /// <typeparam name="TInner">The type of the rows of the other query.</typeparam>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="inner">The other query, of the same database.</param>
    /// <param name="outerKeySelector">The key of a row of this query.</param>
    /// <param name="innerKeySelector">The key of a row of the other query.</param>
    /// <param name="resultSelector">Computes the result of a pair. The second argument is the default value when nothing matches.</param>
    /// <returns>The query, in the order of this one.</returns>
    /// <exception cref="ArgumentException"><paramref name="inner"/> belongs to another database.</exception>
    public LiveQuery<TResult> LeftJoin<TInner, TKey, TResult>(
        LiveQuery<TInner> inner, Func<T, TKey> outerKeySelector, Func<TInner, TKey> innerKeySelector, Func<T, TInner?, TResult> resultSelector)
    {
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new Pipeline<TResult>(Db, SourcesWith(inner), () => new JoinNode<T, TInner, TKey, TResult>(
            CreateNode(), inner.CreateNode(), outerKeySelector, innerKeySelector, resultSelector, keepUnmatched: true));
    }

    /// <summary>
    /// Gives each row the list of the rows of another query that have the same key: a customer with its orders. This is <c>join … into</c> in the query syntax.
    /// </summary>
    /// <typeparam name="TInner">The type of the rows of the other query.</typeparam>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="inner">The other query, of the same database. Its order is the order of each list.</param>
    /// <param name="outerKeySelector">The key of a row of this query.</param>
    /// <param name="innerKeySelector">The key of a row of the other query.</param>
    /// <param name="resultSelector">Computes the result from a row and its list, which is empty when nothing matches.</param>
    /// <returns>The query, in the order of this one.</returns>
    /// <exception cref="ArgumentException"><paramref name="inner"/> belongs to another database.</exception>
    public LiveQuery<TResult> GroupJoin<TInner, TKey, TResult>(
        LiveQuery<TInner> inner, Func<T, TKey> outerKeySelector, Func<TInner, TKey> innerKeySelector, Func<T, IReadOnlyList<TInner>, TResult> resultSelector)
    {
        ArgumentNullException.ThrowIfNull(outerKeySelector);
        ArgumentNullException.ThrowIfNull(innerKeySelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new Pipeline<TResult>(Db, SourcesWith(inner), () => new GroupJoinNode<T, TInner, TKey, TResult>(
            CreateNode(), inner.CreateNode(), outerKeySelector, innerKeySelector, resultSelector));
    }

    /// <summary>Groups the rows that have the same key.</summary>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <param name="keySelector">The key of a row.</param>
    /// <returns>One row per group. Without an <c>orderby</c>, groups come in the order they appeared.</returns>
    public LiveQuery<LiveGroup<TKey, T>> GroupBy<TKey>(Func<T, TKey> keySelector) => GroupBy(keySelector, row => row);

    /// <summary>Groups a value of the rows that have the same key.</summary>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <typeparam name="TElement">The type of the values.</typeparam>
    /// <param name="keySelector">The key of a row.</param>
    /// <param name="elementSelector">The value of a row in its group.</param>
    /// <returns>One row per group. Without an <c>orderby</c>, groups come in the order they appeared.</returns>
    public LiveQuery<LiveGroup<TKey, TElement>> GroupBy<TKey, TElement>(Func<T, TKey> keySelector, Func<T, TElement> elementSelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentNullException.ThrowIfNull(elementSelector);
        return new Pipeline<LiveGroup<TKey, TElement>>(Db, Sources, () => new GroupNode<T, TKey, LiveGroup<TKey, TElement>>(
            CreateNode(), keySelector,
            (key, rows, position) => new(
                new Boxed<TKey>(key), new(key, Array.ConvertAll(rows.ToArray(), r => elementSelector(r.Value))), null, position)));
    }

    /// <summary>Keeps one row of each set of equal rows, the first in the order of the query.</summary>
    /// <returns>The query.</returns>
    public LiveQuery<T> Distinct() =>
        new Pipeline<T>(Db, Sources, () => new GroupNode<T, T, T>(
            CreateNode(), row => row, (key, rows, _) => new(new Boxed<T>(key), rows[0].Value, rows[0].Sort, rows[0].Position)));

    /// <summary>Sorts the rows by a value, smallest first. It replaces an earlier order; add a second criterion with <c>ThenBy</c>.</summary>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    /// <param name="keySelector">The value of a row.</param>
    /// <param name="comparer">Compares two values, or <see langword="null"/> for the default comparer of the type.</param>
    /// <returns>The query. Rows with equal values keep the order in which the collection received them.</returns>
    public OrderedLiveQuery<T> OrderBy<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null) =>
        new(this, OrderedLiveQuery<T>.Level(keySelector, comparer, descending: false));

    /// <summary>Sorts the rows by a value, largest first. It replaces an earlier order; add a second criterion with <c>ThenBy</c>.</summary>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    /// <param name="keySelector">The value of a row.</param>
    /// <param name="comparer">Compares two values, or <see langword="null"/> for the default comparer of the type.</param>
    /// <returns>The query. Rows with equal values keep the order in which the collection received them.</returns>
    public OrderedLiveQuery<T> OrderByDescending<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null) =>
        new(this, OrderedLiveQuery<T>.Level(keySelector, comparer, descending: true));

    /// <summary>Leaves out the first rows.</summary>
    /// <param name="count">The number of rows to leave out.</param>
    /// <returns>The query.</returns>
    public LiveQuery<T> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return new Window<T>(this, count, null);
    }

    /// <summary>Keeps the first rows. When one of them goes away, the next row takes the free place.</summary>
    /// <param name="count">The largest number of rows.</param>
    /// <returns>The query.</returns>
    public LiveQuery<T> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return this is Window<T> { TakeCount: null } window ? new Window<T>(window.Input, window.SkipCount, count) : new Window<T>(this, 0, count);
    }

    private IReadOnlyList<IEngineCollection> SourcesWith<TInner>(LiveQuery<TInner> inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!ReferenceEquals(inner.Db, Db))
            throw new ArgumentException("A query cannot join collections of two databases. Add both collections to the same LiveDb.", nameof(inner));
        return [.. Sources.Union(inner.Sources)];
    }
}

/// <summary>A sorted query, which <see cref="ThenBy"/> sorts further.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
public sealed class OrderedLiveQuery<T> : LiveQuery<T>
{
    private readonly LiveQuery<T> _input;
    private readonly Func<T, SortKey?, SortKey> _sort;

    internal OrderedLiveQuery(LiveQuery<T> input, Func<T, SortKey?, SortKey> sort) : base(input.Db) => (_input, _sort) = (input, sort);

    internal override IReadOnlyList<IEngineCollection> Sources => _input.Sources;

    /// <summary>Sorts the rows that are equal so far by another value, smallest first.</summary>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    /// <param name="keySelector">The value of a row.</param>
    /// <param name="comparer">Compares two values, or <see langword="null"/> for the default comparer of the type.</param>
    /// <returns>The query.</returns>
    public OrderedLiveQuery<T> ThenBy<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null) =>
        Then(Level(keySelector, comparer, descending: false));

    /// <summary>Sorts the rows that are equal so far by another value, largest first.</summary>
    /// <typeparam name="TValue">The type of the value.</typeparam>
    /// <param name="keySelector">The value of a row.</param>
    /// <param name="comparer">Compares two values, or <see langword="null"/> for the default comparer of the type.</param>
    /// <returns>The query.</returns>
    public OrderedLiveQuery<T> ThenByDescending<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer = null) =>
        Then(Level(keySelector, comparer, descending: true));

    internal static Func<T, SortKey?, SortKey> Level<TValue>(Func<T, TValue> keySelector, IComparer<TValue>? comparer, bool descending)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        comparer ??= Comparer<TValue>.Default;
        return (row, next) => new SortKey<TValue>(keySelector(row), comparer, descending, next);
    }

    internal override Node<T> CreateNode() =>
        new MapNode<T, T>(_input.CreateNode(), row => new(row.Key, row.Value, _sort(row.Value, null), row.Position));

    private OrderedLiveQuery<T> Then(Func<T, SortKey?, SortKey> level)
    {
        var first = _sort;
        return new(_input, (row, next) => first(row, level(row, next)));
    }
}

/// <summary>A query made of operators.</summary>
internal sealed class Pipeline<T>(LiveDb db, IReadOnlyList<IEngineCollection> sources, Func<Node<T>> create) : LiveQuery<T>(db)
{
    internal override IReadOnlyList<IEngineCollection> Sources => sources;

    internal override Node<T> CreateNode() => create();
}

/// <summary><c>Skip</c> and <c>Take</c>, joined in one operator when they follow each other.</summary>
internal sealed class Window<T>(LiveQuery<T> input, int skip, int? take) : LiveQuery<T>(input.Db)
{
    public LiveQuery<T> Input => input;

    public int SkipCount => skip;

    public int? TakeCount => take;

    internal override IReadOnlyList<IEngineCollection> Sources => input.Sources;

    internal override Node<T> CreateNode() => new WindowNode<T>(input.CreateNode(), skip, take);
}
