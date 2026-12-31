namespace Klyroo.DB;

/// <summary>Where a collection, or a view of several collections, stands with its data.</summary>
public enum LiveStatus
{
    /// <summary>Nothing has asked for the data yet: a collection starts with its first view or with <see cref="ILiveCollection.PreloadAsync"/>.</summary>
    Idle,

    /// <summary>The first load is running.</summary>
    Loading,

    /// <summary>The data was loaded at least once. It stays <c>Ready</c> when a later refresh fails: <see cref="ILiveCollection.Error"/> then says why.</summary>
    Ready,

    /// <summary>The first load failed and there is nothing to show.</summary>
    Error,
}

/// <summary>What every collection offers, whatever its row type.</summary>
public interface ILiveCollection
{
    /// <summary>The name of the collection, unique in its database.</summary>
    string Name { get; }

    /// <summary>Where the collection stands with its data.</summary>
    LiveStatus Status { get; }

    /// <summary>The error of the last load or refresh, or <see langword="null"/> when it succeeded.</summary>
    Exception? Error { get; }

    /// <summary>When the source last sent data, or <see langword="null"/>.</summary>
    DateTimeOffset? LastSyncedAt { get; }

    /// <summary>The number of rows, optimistic changes included.</summary>
    int Count { get; }

    /// <summary>Starts the synchronization and waits for the first load.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that fails with the error of the first load.</returns>
    Task PreloadAsync(CancellationToken cancellationToken = default);

    /// <summary>Asks the source for the current rows and waits for them.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that fails with the error of the load. The rows already loaded stay.</returns>
    Task RefreshAsync(CancellationToken cancellationToken = default);
}

/// <summary>What the database needs from a collection. The methods marked "locked" run inside the lock of the database.</summary>
internal interface IEngineCollection : ILiveCollection
{
    /// <summary>Whether the rows and the pending writes are kept in the storage.</summary>
    bool IsDurable { get; }

    /// <summary>Whether a waiting write that cannot be read is deleted from the storage.</summary>
    bool DiscardsUnreadableWrites { get; }

    /// <summary>Whether a source or a handler takes part in a write of this kind.</summary>
    bool HasHandler(MutationKind kind);

    /// <summary>Whether the app decides what to do with a conflict.</summary>
    bool ResolvesConflicts { get; }

    /// <summary>Whether a write needs the version that the write before it gave to the row.</summary>
    bool HasVersionTags { get; }

    void Acquire();

    void Release();

    /// <summary>Calls the handlers for the mutations of a transaction. A handler that already succeeded in an earlier attempt is not called again.</summary>
    Task SendAsync(LiveTransaction transaction, CancellationToken cancellationToken);

    /// <summary>After a write reached the server: asks the source for the rows the server now has, if it can give them. Never fails.</summary>
    Task RefreshAfterWriteAsync(LiveTransaction transaction, CancellationToken cancellationToken);

    /// <summary>Finds the rows in conflict, and asks the app about each. Throws when the rows of the server cannot be loaded and must be asked for later.</summary>
    /// <param name="transaction">The transaction that the server refused.</param>
    /// <param name="kind">The handler that failed, or null for the function of the transaction.</param>
    /// <param name="error">The answer of the server.</param>
    /// <param name="cancellationToken">Canceled when the transaction or the database ends.</param>
    /// <returns>What applies the answers, in the lock.</returns>
    Task<ApplyResolution> AskAsync(LiveTransaction transaction, MutationKind? kind, Exception error, CancellationToken cancellationToken);

    /// <summary>Completes with the first load.</summary>
    Task Ready { get; }

    /// <summary>Locked. Turns the remaining optimistic changes of a transaction into rows of the collection.</summary>
    void Settle(LiveTransaction transaction, ICollection<LiveTransaction> rebased);

    /// <summary>Locked. Drops the optimistic changes of a transaction, and gives the transactions that cannot stand without it.</summary>
    void Discard(LiveTransaction transaction, ICollection<LiveTransaction> dependents, ICollection<LiveTransaction> rebased);

    /// <summary>Locked. The transactions that wrote the same rows as this one before it.</summary>
    IEnumerable<LiveTransaction> Predecessors(LiveTransaction transaction);

    /// <summary>Locked. Computes the visible rows again where something changed.</summary>
    void Flush(Tick tick);

    /// <summary>Locked. Puts a mutation read from the storage back in place. Throws when it cannot be read.</summary>
    void Restore(LiveTransaction transaction, StoredMutation stored);

    void Resume();

    void Stop();
}

/// <summary>Locked. Applies the decisions of the app about the conflicts of a transaction. Returns whether it gave a change up.</summary>
internal delegate bool ApplyResolution(ICollection<LiveTransaction> dependents, ICollection<LiveTransaction> rebased);

internal interface IEngineCollection<T> : IEngineCollection
{
    /// <summary>Locked. Every visible row, as inserts.</summary>
    IReadOnlyList<Delta<T>> AllRows();
}
