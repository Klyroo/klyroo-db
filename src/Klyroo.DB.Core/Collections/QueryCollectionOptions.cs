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
    protected internal override CollectionSource<T, TKey>? CreateSource() => new QuerySource<T, TKey>(this);
}

internal sealed class QuerySource<T, TKey>(QueryCollectionOptions<T, TKey> options) : CollectionSource<T, TKey> where TKey : notnull
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _requested;
    private Signal _wake = new();

    /// <summary>Joins the next request, never the one in flight: that one may have read the server before the write that asks for the refresh.</summary>
    protected internal override Task RefreshAsync(CancellationToken cancellationToken)
    {
        Task task;
        lock (_gate)
        {
            task = (_requested ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            _wake.Set();
        }
        return task.WaitAsync(cancellationToken);
    }

    protected internal override void Resume()
    {
        lock (_gate)
        {
            _requested ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            _wake.Set();
        }
    }

    protected internal override async Task RunAsync(CollectionSync<T, TKey> sync, CancellationToken cancellationToken)
    {
        while (true)
        {
            TaskCompletionSource? waiting;
            Signal wake;
            lock (_gate)
            {
                (waiting, _requested) = (_requested, null);
                // A new signal: what is requested from now on is for the next turn.
                wake = _wake = new();
            }
            try
            {
                await LoadAsync(sync, wake, cancellationToken).ConfigureAwait(false);
                waiting?.TrySetResult();
            }
            catch (Exception error)
            {
                // Observed here: nobody may be waiting for a refresh that Resume asked for.
                waiting?.TrySetException(error);
                _ = waiting?.Task.Exception;
                if (cancellationToken.IsCancellationRequested)
                    return;
                sync.Fail(error);
            }
            await wake.WaitAsync(options.RefetchInterval ?? Timeout.InfiniteTimeSpan, sync.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task LoadAsync(CollectionSync<T, TKey> sync, Signal wake, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var point = sync.BeginSnapshot();
            try
            {
                var rows = await options.Fetch(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"The Fetch of the collection \"{options.Name}\" returned null. Return an empty list when there is no row.");
                sync.Replace(rows, point);
                return;
            }
            catch (Exception) when (attempt <= options.Retries && !cancellationToken.IsCancellationRequested)
            {
                await wake.WaitAsync(Backoff.Delay(attempt, TimeSpan.FromSeconds(30)), sync.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
