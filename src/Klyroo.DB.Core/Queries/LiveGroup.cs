using System.Collections;
using System.Collections.ObjectModel;

namespace Klyroo.DB;

/// <summary>
/// The rows of a query that share a key, as <c>group … by … into g</c> gives them. It is an immutable list, so every LINQ aggregate works on it:
/// <c>g.Count</c>, <c>g.Sum(o =&gt; o.Total)</c>, <c>g.Max(o =&gt; o.Date)</c>. When a row changes, only the groups it leaves or joins are computed again.
/// </summary>
/// <typeparam name="TKey">The type of the key.</typeparam>
/// <typeparam name="T">The type of the rows.</typeparam>
public sealed class LiveGroup<TKey, T> : IGrouping<TKey, T>, IReadOnlyList<T>
{
    private readonly ReadOnlyCollection<T> _rows;

    internal LiveGroup(TKey key, T[] rows) => (Key, _rows) = (key, Array.AsReadOnly(rows));

    /// <inheritdoc/>
    public TKey Key { get; }

    /// <summary>The number of rows. A group always has at least one.</summary>
    public int Count => _rows.Count;

    /// <summary>The row at a position, in the order of the query.</summary>
    /// <param name="index">The position, from 0.</param>
    public T this[int index] => _rows[index];

    /// <inheritdoc/>
    public IEnumerator<T> GetEnumerator() => _rows.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
