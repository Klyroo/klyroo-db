namespace Klyroo.DB;

/// <summary>
/// A collection loaded by a request: the usual REST, gRPC or EF Core case. The request returns every row of the collection, and runs again after a write, on
/// <see cref="ILiveCollection.RefreshAsync"/>, at an interval, and when the connection comes back.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public class QueryCollectionOptions<T, TKey> : CollectionOptions<T, TKey> where TKey : notnull
{
    /// <summary>
    /// Loads the rows: <c>async ct =&gt; await http.GetFromJsonAsync&lt;Todo[]&gt;("todos", ct)</c>. The result is the whole collection, so a row that is
    /// missing from it is deleted. Throw when the request fails; <see langword="null"/> is also an error.
    /// </summary>
    public required Func<CancellationToken, Task<IEnumerable<T>?>> Fetch { get; init; }

    /// <summary>Loads again at this interval while a view observes the collection. The default is never.</summary>
    public TimeSpan? RefetchInterval { get; init; }

    /// <summary>How many times a failed request is sent again, after one, two, then four seconds. The default is 3.</summary>
    public int Retries { get; init; } = 3;

    /// <inheritdoc/>
    protected internal override CollectionSource<T, TKey>? CreateSource() => new PollingSource<T, TKey>(RefetchInterval, Retries, async (sync, cancellationToken) =>
    {
        var point = sync.BeginSnapshot();
        var rows = await Fetch(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The Fetch of the collection \"{Name}\" returned null. Return an empty list when there is no row.");
        sync.Replace(rows, point);
    });
}
