namespace Klyroo.DB;

/// <summary>
/// A collection loaded once, then by its changes: each request says how far the last answer went, and receives what changed since. With a storage, that place is
/// kept with the rows, so an app that starts again asks only for what it missed. The API must know the deleted rows; without that, use
/// <see cref="QueryCollectionOptions{T,TKey}"/>.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public class DeltaCollectionOptions<T, TKey> : CollectionOptions<T, TKey> where TKey : notnull
{
    /// <summary>
    /// Loads what changed since a cursor, the <see cref="SyncBatch{T,TKey}.Cursor"/> of the last answer. The first argument is <see langword="null"/> when there is none:
    /// return every row, as <see cref="QueryCollectionOptions{T,TKey}.Fetch"/> does. When the cursor is too old for the server, return every row too, with
    /// <see cref="SyncBatch{T,TKey}.IsSnapshot"/>. Throw when the request fails; <see langword="null"/> is also an error.
    /// </summary>
    /// <remarks>
    /// An answer contains every change that was committed before the request, those of this app included, in <see cref="SyncBatch{T,TKey}.Upserts"/> or
    /// <see cref="SyncBatch{T,TKey}.Deletes"/>. The same change can come twice, and must never be skipped: a cursor made of a clock can miss a row whose transaction was
    /// long, a number that grows with each commit cannot.
    /// <para>When the server also pushes, let the push call <see cref="ILiveCollection.RefreshAsync"/> rather than <see cref="LiveCollection{T,TKey}.ApplyFromServer"/>: nothing says
    /// whether a pushed row is older than the last answer, and an older one would stay.</para>
    /// </remarks>
    public required Func<string?, CancellationToken, Task<SyncBatch<T, TKey>?>> FetchChanges { get; init; }

    /// <summary>Asks for the changes at this interval while a view observes the collection. The default is never.</summary>
    public TimeSpan? RefetchInterval { get; init; }

    /// <summary>How many times a failed request is sent again, after one, two, then four seconds. The default is 3.</summary>
    public int Retries { get; init; } = 3;

    /// <inheritdoc/>
    protected internal override CollectionSource<T, TKey>? CreateSource() => new PollingSource<T, TKey>(RefetchInterval, Retries, LoadAsync);

    private async Task LoadAsync(CollectionSync<T, TKey> sync, CancellationToken cancellationToken)
    {
        // Again when a row was written here during the request: nobody knows which of the two is the last one, so the answer was not taken as a whole. A few times
        // only, for a collection that is written without end: the cursor waits, and nothing is lost.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var point = sync.BeginSnapshot();
            var cursor = sync.Cursor;
            var batch = await FetchChanges(cursor.Value, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The FetchChanges of the collection \"{Name}\" returned null. Return an empty batch when nothing changed.");
            if (sync.ApplySince(cursor, cursor.Value is null ? batch with { IsSnapshot = true } : batch, point))
                return;
        }
    }
}
