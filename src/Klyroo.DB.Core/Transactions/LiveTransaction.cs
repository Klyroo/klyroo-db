namespace Klyroo.DB;

/// <summary>Where a transaction stands.</summary>
public enum TransactionState
{
    /// <summary>It accepts writes, which are visible in this app only.</summary>
    Open,

    /// <summary>It was committed, and waits for the server.</summary>
    Pending,

    /// <summary>The server accepted it.</summary>
    Completed,

    /// <summary>The server refused it, and its changes were rolled back. See <see cref="LiveTransaction.Error"/>.</summary>
    Failed,

    /// <summary>The app rolled it back.</summary>
    RolledBack,
}

/// <summary>
/// A set of writes that succeed or fail together. <c>Insert</c>, <c>Update</c> and <c>Delete</c> return one each; <see cref="LiveDb.BeginTransaction"/> starts
/// one that covers several rows and collections.
/// </summary>
public sealed class LiveTransaction : IDisposable
{
    private readonly LiveDb _db;
    private readonly TaskCompletionSource _persisted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stored = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cancellation = new();

    internal LiveTransaction(LiveDb db, Guid id, DateTimeOffset createdAt, Func<LiveTransaction, CancellationToken, Task>? persist = null) =>
        (_db, Id, CreatedAt, Persist) = (db, id, createdAt, persist);

    /// <summary>Identifies the transaction, and stays the same when it is sent again: use it as an idempotency key.</summary>
    public Guid Id { get; }

    /// <summary>When the transaction was created.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Where the transaction stands.</summary>
    public TransactionState State { get; internal set; }

    /// <summary>Why the transaction failed, or the last error of a durable one that will be sent again.</summary>
    public Exception? Error { get; internal set; }

    /// <summary>How many times it was sent.</summary>
    public int Attempts { get; internal set; }

    /// <summary>The net change of each row, in the order of the first write of each.</summary>
    public IReadOnlyList<LiveMutation> Mutations => _db.Locked(() => (IReadOnlyList<LiveMutation>)[.. Items]);

    /// <summary>
    /// Completes when the server accepted the transaction and its rows are in the collections. It fails with the error of the handler, and is canceled by
    /// <see cref="Rollback"/>. An app need not await it: <see cref="LiveDb.TransactionFailed"/> reports every failure.
    /// </summary>
    public Task Persisted => _persisted.Task;

    /// <summary>Completes when a durable transaction is written in the storage: from then on it survives a restart. At once when it is not durable.</summary>
    public Task Stored => _stored.Task;

    /// <summary>Whether the transaction survives a restart of the app until the server accepts it.</summary>
    public bool IsDurable { get; internal set; }

    internal List<LiveMutation> Items { get; } = [];

    internal Func<LiveTransaction, CancellationToken, Task>? Persist { get; }

    /// <summary>The handlers that succeeded, by collection and kind, with what they confirmed.</summary>
    internal Dictionary<(IEngineCollection, MutationKind), object> Done { get; } = [];

    /// <summary>The clock of the database when the server accepted the transaction, or 0.</summary>
    internal long SentAt { get; set; }

    internal bool IsSending { get; set; }

    /// <summary>Whether it was read from the storage: it then comes before every transaction of this run.</summary>
    internal bool IsRestored { get; init; }

    /// <summary>The work that sends it.</summary>
    internal Task Processing { get; set; } = Task.CompletedTask;

    /// <summary>The transactions to wait for.</summary>
    internal List<LiveTransaction> Predecessors { get; } = [];

    /// <summary>Completes, and never fails, when the server answered or when the transaction was given up.</summary>
    internal Task Sent => _sent.Task;

    internal CancellationToken Token => _cancellation.Token;

    internal bool BelongsTo(LiveDb db) => ReferenceEquals(_db, db);

    internal IEnumerable<IEngineCollection> Collections => Items.Select(m => m.Owner).Distinct();

    /// <summary>Sends the transaction to the server.</summary>
    /// <returns><see cref="Persisted"/>.</returns>
    /// <exception cref="InvalidOperationException">The transaction is no longer open.</exception>
    public Task CommitAsync()
    {
        _db.CommitTransaction(this);
        return Persisted;
    }

    /// <summary>
    /// Undoes the changes, before the commit or while the transaction waits for the server. A request already sent is canceled, but the server may have received
    /// it: the collections are then loaded again.
    /// </summary>
    /// <returns><see langword="false"/> when it is too late: the transaction completed or failed.</returns>
    public bool Rollback() => _db.RollbackTransaction(this);

    /// <summary>Rolls the transaction back if it was not committed.</summary>
    public void Dispose()
    {
        if (State == TransactionState.Open)
            Rollback();
    }

    internal void MarkStored() => _stored.TrySetResult();

    internal void MarkSent() => _sent.TrySetResult();

    /// <summary>The database goes away before the transaction was sent. A durable one is sent by the next run of the app.</summary>
    internal void Abandon()
    {
        _sent.TrySetResult();
        _stored.TrySetResult();
        _persisted.TrySetCanceled();
    }

    /// <summary>Completes the tasks. Runs outside the lock.</summary>
    internal void Finish()
    {
        _sent.TrySetResult();
        _stored.TrySetResult();
        switch (State)
        {
            case TransactionState.Failed:
                _persisted.TrySetException(Error!);
                // Observed: TransactionFailed reports the error to an app that does not await the task.
                _ = _persisted.Task.Exception;
                break;
            case TransactionState.RolledBack:
                _persisted.TrySetCanceled();
                _cancellation.Cancel();
                break;
            default:
                _persisted.TrySetResult();
                break;
        }
    }
}

/// <summary>A write was given up because it changes a row whose insert was refused.</summary>
/// <param name="innerException">Why the insert was refused.</param>
public sealed class DependentTransactionException(Exception? innerException)
    : Exception("The row was never created: the transaction that inserted it failed or was rolled back.", innerException);
