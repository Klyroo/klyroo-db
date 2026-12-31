using System.Numerics;

namespace Klyroo.DB;

/// <summary>
/// A query over the collections of a <see cref="LiveDb"/>, written with the LINQ operators or with the C# query syntax. A query is a description: it holds
/// no rows and costs nothing until <see cref="Observe"/> turns it into a <see cref="LiveView{T}"/>. It can be kept in a field, shared, and used as the
/// source of another query.
/// </summary>
/// <remarks>
/// The lambdas are compiled delegates, never expression trees, so a query runs under NativeAOT. They run again when a row changes, on any thread and
/// inside the lock of the database: keep them pure and fast. A variable they capture is read when a row changes, not when the variable does: for a value that
/// changes, use a <see cref="LiveParameter{T}"/>.
/// </remarks>
/// <typeparam name="T">The type of the rows.</typeparam>
public abstract class LiveQuery<T>
{
    private protected LiveQuery(LiveDb db) => Db = db;

    /// <summary>The database the query reads.</summary>
    public LiveDb Db { get; }

    internal abstract IReadOnlyList<IEngineInput> Sources { get; }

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

    /// <summary>
    /// Keeps the rows that match a condition on a value that changes: <c>Where(search, (t, text) =&gt; t.Title.Contains(text))</c>. When the parameter changes, the
    /// condition runs again on the rows of this query, and the view goes to the new result in one step.
    /// </summary>
    /// <typeparam name="TValue">The type of the parameter.</typeparam>
    /// <param name="parameter">The parameter, of the same database.</param>
    /// <param name="predicate">The condition. It receives a row and the value of the parameter.</param>
    /// <returns>The query.</returns>
    /// <exception cref="ArgumentException"><paramref name="parameter"/> belongs to another database.</exception>
    public LiveQuery<T> Where<TValue>(LiveParameter<TValue> parameter, Func<T, TValue, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new Pipeline<T>(Db, SourcesWith(parameter), () => new WhereNode<T, TValue>(CreateNode(), parameter, predicate));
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

    /// <summary>Puts the rows of another query after those of this one. A row that is in both comes twice.</summary>
    /// <param name="second">The other query, of the same database.</param>
    /// <returns>The query: the rows of this one in their order, then those of the other in theirs.</returns>
    /// <exception cref="ArgumentException"><paramref name="second"/> belongs to another database.</exception>
    public LiveQuery<T> Concat(LiveQuery<T> second) =>
        new Pipeline<T>(Db, SourcesWith(second), () => new ConcatNode<T>(CreateNode(), second.CreateNode()));

    /// <summary>Like <see cref="Concat"/>, and keeps one row of each set of equal rows.</summary>
    /// <param name="second">The other query, of the same database.</param>
    /// <returns>The query.</returns>
    /// <exception cref="ArgumentException"><paramref name="second"/> belongs to another database.</exception>
    public LiveQuery<T> Union(LiveQuery<T> second) => Concat(second).Distinct();

    /// <summary>Gives one row per element of a list that each row holds: <c>posts.SelectMany(p =&gt; p.Tags)</c>.</summary>
    /// <typeparam name="TResult">The type of the elements.</typeparam>
    /// <param name="selector">The list of a row.</param>
    /// <returns>The query, in the order of this one, then of each list.</returns>
    public LiveQuery<TResult> SelectMany<TResult>(Func<T, IEnumerable<TResult>> selector) => SelectMany(selector, (_, element) => element);

    /// <summary>
    /// Pairs each row with the elements of a list that it holds: <c>from p in posts from tag in p.Tags select …</c>. To pair the rows of two collections, use
    /// <c>Join</c>.
    /// </summary>
    /// <typeparam name="TElement">The type of the elements.</typeparam>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="collectionSelector">The list of a row.</param>
    /// <param name="resultSelector">Computes the result from a row and an element.</param>
    /// <returns>The query, in the order of this one, then of each list.</returns>
    public LiveQuery<TResult> SelectMany<TElement, TResult>(Func<T, IEnumerable<TElement>> collectionSelector, Func<T, TElement, TResult> resultSelector)
    {
        ArgumentNullException.ThrowIfNull(collectionSelector);
        ArgumentNullException.ThrowIfNull(resultSelector);
        return new Pipeline<TResult>(Db, Sources, () => new SelectManyNode<T, TElement, TResult>(CreateNode(), collectionSelector, resultSelector));
    }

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
        return new Window<T>(this, Sources, () => count, null);
    }

    /// <summary>Leaves out the first rows, as many as a value that changes says: <c>Skip(page, p =&gt; p * 20)</c>.</summary>
    /// <typeparam name="TValue">The type of the parameter.</typeparam>
    /// <param name="parameter">The parameter, of the same database.</param>
    /// <param name="count">The number of rows to leave out. A negative number is 0.</param>
    /// <returns>The query.</returns>
    /// <exception cref="ArgumentException"><paramref name="parameter"/> belongs to another database.</exception>
    public LiveQuery<T> Skip<TValue>(LiveParameter<TValue> parameter, Func<TValue, int> count) =>
        new Window<T>(this, SourcesWith(parameter), Read(parameter, count), null);

    /// <summary>Keeps the first rows. When one of them goes away, the next row takes the free place.</summary>
    /// <param name="count">The largest number of rows.</param>
    /// <returns>The query.</returns>
    public LiveQuery<T> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Take(Sources, () => count);
    }

    /// <summary>Keeps the first rows, as many as a value that changes says: <c>Take(shown, n =&gt; n)</c> for a "show more" button.</summary>
    /// <typeparam name="TValue">The type of the parameter.</typeparam>
    /// <param name="parameter">The parameter, of the same database.</param>
    /// <param name="count">The largest number of rows. A negative number is 0.</param>
    /// <returns>The query.</returns>
    /// <exception cref="ArgumentException"><paramref name="parameter"/> belongs to another database.</exception>
    public LiveQuery<T> Take<TValue>(LiveParameter<TValue> parameter, Func<TValue, int> count) => Take(SourcesWith(parameter), Read(parameter, count));

    /// <summary>The number of rows, as a live value.</summary>
    /// <returns>The value. Call <see cref="LiveScalar{T}.Observe"/>.</returns>
    public LiveScalar<int> LiveCount() => Scalar<int>(() =>
    {
        var count = 0;
        return changes => count += Added(changes);
    });

    /// <summary>Whether there is a row, as a live value. Unlike <see cref="LiveCount"/>, it does not change with each row.</summary>
    /// <returns>The value. Call <see cref="LiveScalar{T}.Observe"/>.</returns>
    public LiveScalar<bool> LiveAny() => Scalar<bool>(() =>
    {
        var count = 0;
        return changes => (count += Added(changes)) > 0;
    });

    /// <summary>The sum of a value of the rows, as a live value.</summary>
    /// <typeparam name="TValue">The type of the value: <see cref="int"/>, <see cref="decimal"/>, <see cref="double"/> or any other number.</typeparam>
    /// <param name="selector">The value of a row. For a value that can be null, choose what it counts for: <c>t =&gt; t.Hours ?? 0</c>.</param>
    /// <returns>The value, 0 without a row. Call <see cref="LiveScalar{T}.Observe"/>.</returns>
    /// <remarks>A sum that is too large for the type is an error of the value, as it is in LINQ. The order in which a <see cref="double"/> is added can differ from LINQ.</remarks>
    public LiveScalar<TValue> LiveSum<TValue>(Func<T, TValue> selector) where TValue : INumberBase<TValue>
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Scalar<TValue>(() => new Sum<T, TValue>(selector).Apply);
    }

    /// <summary>The first row in the order of the query, as a live value: <c>orders.OrderByDescending(o =&gt; o.Date).LiveFirst()</c> is the last order.</summary>
    /// <returns>The value, which is the default one without a row. Call <see cref="LiveScalar{T}.Observe"/>.</returns>
    public LiveScalar<T?> LiveFirst() => Scalar<T?>(() =>
    {
        var rows = new SortedRows<T>();
        return changes =>
        {
            rows.Apply(changes);
            return rows.Count == 0 ? default : rows[0].Value;
        };
    });

    private static int Added(IReadOnlyList<Delta<T>> changes)
    {
        var added = 0;
        foreach (var (old, @new) in changes)
            added += (@new is null ? 0 : 1) - (old is null ? 0 : 1);
        return added;
    }

    /// <param name="create">Creates what computes the value of one view. It keeps what it needs from a change to the next.</param>
    private LiveScalar<TResult> Scalar<TResult>(Func<Func<IReadOnlyList<Delta<T>>, TResult>> create) =>
        new(new Pipeline<TResult>(Db, Sources, () => new ScalarNode<T, TResult>(CreateNode(), create())));

    private Window<T> Take(IReadOnlyList<IEngineInput> sources, Func<int> count) =>
        this is Window<T> { TakeCount: null } window ? new(window.Input, sources, window.SkipCount, count) : new(this, sources, () => 0, count);

    private static Func<int> Read<TValue>(LiveParameter<TValue> parameter, Func<TValue, int> count)
    {
        ArgumentNullException.ThrowIfNull(count);
        return () => Math.Max(0, count(parameter.Value));
    }

    private IReadOnlyList<IEngineInput> SourcesWith<TValue>(LiveParameter<TValue> parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        if (!ReferenceEquals(parameter.Db, Db))
            throw new ArgumentException("A query cannot use the parameter of another database. Create it with CreateParameter of the same LiveDb.", nameof(parameter));
        return [.. Sources.Union([parameter])];
    }

    private IReadOnlyList<IEngineInput> SourcesWith<TInner>(LiveQuery<TInner> inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!ReferenceEquals(inner.Db, Db))
            throw new ArgumentException("A query cannot use collections of two databases. Add both collections to the same LiveDb.", nameof(inner));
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

    internal override IReadOnlyList<IEngineInput> Sources => _input.Sources;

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
internal sealed class Pipeline<T>(LiveDb db, IReadOnlyList<IEngineInput> sources, Func<Node<T>> create) : LiveQuery<T>(db)
{
    internal override IReadOnlyList<IEngineInput> Sources => sources;

    internal override Node<T> CreateNode() => create();
}

/// <summary><c>Skip</c> and <c>Take</c>, joined in one operator when they follow each other.</summary>
internal sealed class Window<T>(LiveQuery<T> input, IReadOnlyList<IEngineInput> sources, Func<int> skip, Func<int>? take) : LiveQuery<T>(input.Db)
{
    public LiveQuery<T> Input => input;

    public Func<int> SkipCount => skip;

    public Func<int>? TakeCount => take;

    internal override IReadOnlyList<IEngineInput> Sources => sources;

    internal override Node<T> CreateNode() => new WindowNode<T>(input.CreateNode(), skip, take);
}
