namespace Klyroo.DB;

/// <summary>
/// Groups writes that follow each other closely into one transaction: each one is visible at once, and the server receives the net result when the user pauses.
/// Create one per field or per page with <see cref="LiveDb.Debounce"/>.
/// </summary>
public sealed class LiveDebouncer : IDisposable
{
    private readonly Lock _gate = new();
    private readonly LiveDb _db;
    private readonly TimeSpan _quietPeriod;
    private readonly Func<LiveTransaction, CancellationToken, Task>? _persist;
    private readonly ITimer _timer;
    private LiveTransaction? _transaction;
    private bool _disposed;

    internal LiveDebouncer(LiveDb db, TimeSpan quietPeriod, Func<LiveTransaction, CancellationToken, Task>? persist)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quietPeriod, TimeSpan.Zero);
        (_db, _quietPeriod, _persist) = (db, quietPeriod, persist);
        _timer = db.Options.TimeProvider.CreateTimer(_ => Send(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Writes, and starts the quiet period again: <c>typing.Run(tx =&gt; notes.Update(id, n =&gt; n with { Text = text }, tx))</c>.</summary>
    /// <param name="write">Writes with the transaction it receives.</param>
    /// <returns>The transaction, shared by the writes that are sent together.</returns>
    /// <exception cref="ObjectDisposedException">The debouncer is disposed.</exception>
    public LiveTransaction Run(Action<LiveTransaction> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // The transaction can have been rolled back since the last write.
            if (_transaction is not { State: TransactionState.Open })
                _transaction = _db.BeginTransaction(_persist);
            write(_transaction);
            _timer.Change(_quietPeriod, Timeout.InfiniteTimeSpan);
            return _transaction;
        }
    }

    /// <summary>Sends now what is waiting.</summary>
    /// <returns>A task that completes when the server accepted it.</returns>
    public Task FlushAsync() => Send();

    /// <summary>Sends what is waiting, then stops.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _timer.Dispose();
        _ = Send();
    }

    private Task Send()
    {
        LiveTransaction? transaction;
        lock (_gate)
        {
            (transaction, _transaction) = (_transaction, null);
            if (transaction is not { State: TransactionState.Open })
                return Task.CompletedTask;
        }
        try
        {
            return transaction.CommitAsync();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            // The database is gone, or the transaction ended in between: there is nothing left to send.
            return Task.CompletedTask;
        }
    }
}
