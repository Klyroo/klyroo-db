namespace Klyroo.DB;

/// <summary>Loads by request: at the start, when it is asked to, and at an interval. A request that fails is sent again.</summary>
internal sealed class PollingSource<T, TKey>(TimeSpan? interval, int retries, Func<CollectionSync<T, TKey>, CancellationToken, Task> load) : CollectionSource<T, TKey>
    where TKey : notnull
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
                // The collection first: who waits for the refresh, or for the write that asked for it, reads the error as soon as it ends.
                if (!cancellationToken.IsCancellationRequested)
                    sync.Fail(error);
                // Observed here: nobody may be waiting for a refresh that Resume asked for.
                waiting?.TrySetException(error);
                _ = waiting?.Task.Exception;
                if (cancellationToken.IsCancellationRequested)
                    return;
            }
            await wake.WaitAsync(interval ?? Timeout.InfiniteTimeSpan, sync.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task LoadAsync(CollectionSync<T, TKey> sync, Signal wake, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await load(sync, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (attempt <= retries && !cancellationToken.IsCancellationRequested)
            {
                await wake.WaitAsync(Backoff.Delay(attempt, TimeSpan.FromSeconds(30)), sync.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
