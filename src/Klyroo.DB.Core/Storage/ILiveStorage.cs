using System.Text.Json.Serialization;

namespace Klyroo.DB;

/// <summary>
/// Keeps rows and waiting transactions on the device. <c>Klyroo.DB.Sqlite</c> has one for MAUI and desktop apps, <c>Klyroo.DB</c> one for the browser.
/// The database calls it from one operation at a time.
/// </summary>
public interface ILiveStorage : IAsyncDisposable
{
    /// <summary>Reads the rows of a collection.</summary>
    /// <param name="collection">The name of the collection.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The rows, in the order they were first written.</returns>
    ValueTask<IReadOnlyList<StoredRow>> LoadRowsAsync(string collection, CancellationToken cancellationToken);

    /// <summary>Writes and deletes rows of a collection, all or none.</summary>
    /// <param name="collection">The name of the collection.</param>
    /// <param name="upserts">The rows to add or replace.</param>
    /// <param name="deletes">The keys of the rows to delete.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the rows are safe.</returns>
    ValueTask SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken);

    /// <summary>Reads the transactions that wait for the server. When several instances share the storage, each transaction goes to one of them only.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The transactions, in the order they were first saved.</returns>
    ValueTask<IReadOnlyList<StoredTransaction>> LoadTransactionsAsync(CancellationToken cancellationToken);

    /// <summary>Adds a transaction, or replaces the one with the same id without changing its place.</summary>
    /// <param name="transaction">The transaction.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the transaction is safe.</returns>
    ValueTask SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken);

    /// <summary>Removes a transaction that the server accepted or refused.</summary>
    /// <param name="id">The id of the transaction.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the transaction is gone.</returns>
    ValueTask RemoveTransactionAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Deletes everything.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the storage is empty.</returns>
    ValueTask ClearAsync(CancellationToken cancellationToken);
}

/// <summary>A row in a storage.</summary>
/// <param name="Key">The text of its key.</param>
/// <param name="Json">The row.</param>
public sealed record StoredRow(string Key, string Json)
{
    /// <summary>
    /// The <see cref="CollectionOptions{T,TKey}.SchemaVersion"/> of the collection when the row was written. A storage gives it back as it was; a row without one is
    /// at version 0.
    /// </summary>
    public int Version { get; init; }

    /// <summary>Why an <see cref="EncodedLiveStorage"/> could not decode the row.</summary>
    internal Exception? Unreadable { get; init; }

    /// <summary>Whether the row must be written again, because it was stored without the codec.</summary>
    internal bool IsOutdated { get; init; }
}

/// <summary>A transaction in a storage.</summary>
/// <param name="Id">Its id.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="Mutations">Its changes.</param>
public sealed record StoredTransaction(Guid Id, DateTimeOffset CreatedAt, IReadOnlyList<StoredMutation> Mutations)
{
    /// <summary>See <see cref="StoredRow.IsOutdated"/>.</summary>
    internal bool IsOutdated { get; init; }
}

/// <summary>The change of one row in a storage.</summary>
/// <param name="Collection">The name of the collection.</param>
/// <param name="Kind">What it does.</param>
/// <param name="Original">The row before, as JSON.</param>
/// <param name="Modified">The row after, as JSON.</param>
public sealed record StoredMutation(string Collection, MutationKind Kind, string? Original, string? Modified)
{
    /// <summary>The <see cref="CollectionOptions{T,TKey}.SchemaVersion"/> of the collection when the change was written. See <see cref="StoredRow.Version"/>.</summary>
    public int Version { get; init; }

    /// <summary>Whether the server refused the change because somebody else changed the row, and the user has not decided yet.</summary>
    public bool IsConflicted { get; init; }

    /// <summary>With <see cref="IsConflicted"/>, the row of the server, as JSON. <see langword="null"/> when the server has none.</summary>
    public string? Server { get; init; }

    /// <summary>See <see cref="StoredRow.Unreadable"/>.</summary>
    internal Exception? Unreadable { get; init; }
}

/// <summary>The JSON of the records of a storage, without reflection.</summary>
[JsonSourceGenerationOptions(UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoredTransaction))]
[JsonSerializable(typeof(StoredRow[]))]
[JsonSerializable(typeof(StoredTransaction[]))]
[JsonSerializable(typeof(string))]
public sealed partial class LiveStorageJsonContext : JsonSerializerContext;
