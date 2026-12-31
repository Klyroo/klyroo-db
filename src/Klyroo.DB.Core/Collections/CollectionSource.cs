namespace Klyroo.DB;

/// <summary>Feeds a collection with the rows of a server, a device or a file. Derive from it to connect a sync engine.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public abstract class CollectionSource<T, TKey> where TKey : notnull
{
    /// <summary>
    /// Runs while the collection is observed. Write what the server sends to <paramref name="sync"/> until the token is canceled. It is called again when a view
    /// comes back after the idle timeout.
    /// </summary>
    /// <param name="sync">Receives the rows. It ignores what is written after the token is canceled.</param>
    /// <param name="cancellationToken">Canceled when the collection stops.</param>
    /// <returns>A task that ends with the synchronization.</returns>
    protected internal abstract Task RunAsync(CollectionSync<T, TKey> sync, CancellationToken cancellationToken);

    /// <summary>
    /// Brings the current rows. When it returns, a snapshot that began after the call must have been written with <see cref="CollectionSync{T,TKey}.Replace"/>.
    /// The default does nothing, which suits a source that receives every change by itself.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that fails when the rows cannot be loaded.</returns>
    protected internal virtual Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Called when the connection may be back: retry now instead of waiting. The default does nothing.</summary>
    protected internal virtual void Resume() { }
}

/// <summary>A point in time of a database, taken before a snapshot is requested. It tells which local writes the snapshot already contains.</summary>
public readonly record struct SyncPoint
{
    internal SyncPoint(long clock) => Clock = clock;

    internal long Clock { get; }
}

/// <summary>What a <see cref="CollectionSource{T,TKey}"/> writes to.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public sealed class CollectionSync<T, TKey> where TKey : notnull
{
    private readonly LiveCollection<T, TKey> _collection;

    internal CollectionSync(LiveCollection<T, TKey> collection) => _collection = collection;

    /// <summary>Set to false, in the lock of the database, when the run ends.</summary>
    internal bool IsActive { get; set; } = true;

    /// <summary>The clock of the database, for delays.</summary>
    public TimeProvider TimeProvider => _collection.Db.Options.TimeProvider;

    /// <summary>Call it before you ask the server for a snapshot, and give the result to <see cref="Replace"/>.</summary>
    /// <returns>The point.</returns>
    public SyncPoint BeginSnapshot() => new(_collection.Db.NextClock());

    /// <summary>
    /// Replaces the rows by a complete snapshot: a row that is missing from it is deleted. Local writes that reached the server before <paramref name="point"/>
    /// are part of the snapshot and stop being optimistic in the same change; rows written after it are kept.
    /// </summary>
    /// <param name="rows">Every row of the server. When a key appears twice, the last one counts.</param>
    /// <param name="point">The result of <see cref="BeginSnapshot"/>, taken before the request.</param>
    public void Replace(IEnumerable<T> rows, SyncPoint point) => _collection.Replace(this, rows, point);

    /// <summary>Applies changes pushed by the server, in one step.</summary>
    /// <param name="batch">The changes. With <see cref="SyncBatch{T,TKey}.IsSnapshot"/>, prefer <see cref="Replace"/>, which knows when the snapshot was taken.</param>
    public void Apply(SyncBatch<T, TKey> batch) => _collection.Apply(this, batch);

    /// <summary>How far the rows of the collection go. Without a value, they must all be loaded.</summary>
    internal CursorPoint Cursor => _collection.Cursor;

    /// <summary>
    /// Applies the answer to a request made at <paramref name="point"/> for what follows a cursor. Returns false when the rows were written here since: the cursor then stays
    /// where it is.
    /// </summary>
    internal bool ApplySince(CursorPoint cursor, SyncBatch<T, TKey> batch, SyncPoint point) => _collection.ApplySince(this, cursor, batch, point);

    /// <summary>Says that the first load is done. <see cref="Replace"/> and <see cref="Apply"/> do it too.</summary>
    public void MarkReady() => _collection.MarkReady(this);

    /// <summary>Reports that the server cannot be reached. The rows stay; the status becomes <see cref="LiveStatus.Error"/> only if nothing was loaded yet.</summary>
    /// <param name="error">The error.</param>
    public void Fail(Exception error) => _collection.Fail(this, error);
}

/// <summary>Changes sent by a server. It is a plain record, so it can be the message of a SignalR stream, of server-sent events or of a queue.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public sealed record SyncBatch<T, TKey> where TKey : notnull
{
    /// <summary>The rows that were added or changed, complete.</summary>
    public IReadOnlyList<T> Upserts { get; init; } = [];

    /// <summary>The keys of the rows that were deleted.</summary>
    public IReadOnlyList<TKey> Deletes { get; init; } = [];

    /// <summary>Whether <see cref="Upserts"/> holds every row, so that the others are deleted. The first message of a connection should be a snapshot.</summary>
    public bool IsSnapshot { get; init; }

    /// <summary>
    /// How far the changes go, in the words of the server: <see cref="DeltaCollectionOptions{T,TKey}"/> gives it back with the next request. Without one, the next
    /// request asks for every row. The other collections do not use it.
    /// </summary>
    public string? Cursor { get; init; }
}
