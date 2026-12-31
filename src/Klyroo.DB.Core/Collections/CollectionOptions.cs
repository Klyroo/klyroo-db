using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Klyroo.DB;

/// <summary>What becomes of what is in the storage and that the app can no longer read. In every case <see cref="LiveDb.BackgroundError"/> says it.</summary>
public enum StoredSchemaMismatchPolicy
{
    /// <summary>
    /// It stays in the storage, out of the way: a version of the app that can read it may come back. The rows come from the server again, and a waiting write is
    /// not sent.
    /// </summary>
    Keep,

    /// <summary>The rows are deleted from the storage. Waiting writes are kept there, as with <see cref="Keep"/>: they are the only copy of what the user did.</summary>
    DiscardRows,

    /// <summary>The rows are deleted from the storage, and the waiting writes with them. What the user did offline is lost.</summary>
    DiscardRowsAndWrites,
}

/// <summary>
/// Describes a collection. This class on its own makes a local collection, whose rows live in the app: a selection, a draft, a preference.
/// <see cref="QueryCollectionOptions{T,TKey}"/> loads the rows from an API, <see cref="StreamCollectionOptions{T,TKey}"/> receives them from a server push,
/// and a class of your own can override <see cref="CreateSource"/> for anything else.
/// </summary>
/// <typeparam name="T">The type of the rows. Use an immutable record: rows are shared by every view, and compared to find what changed.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public class CollectionOptions<T, TKey> where TKey : notnull
{
    /// <summary>Creates empty options.</summary>
    public CollectionOptions() { }

    /// <summary>Creates options with the two members every collection needs.</summary>
    /// <param name="name">The name of the collection.</param>
    /// <param name="key">The key of a row.</param>
    [SetsRequiredMembers]
    public CollectionOptions(string name, Func<T, TKey> key) => (Name, Key) = (name, key);

    /// <summary>The name of the collection, unique in its database. It also names the rows in the storage, so keep it stable between releases.</summary>
    public required string Name { get; init; }

    /// <summary>The key of a row. It must not change during the life of the row; create it on the client with <see cref="Guid.CreateVersion7()"/> when you can.</summary>
    public required Func<T, TKey> Key { get; init; }

    /// <summary>
    /// Tells whether two versions of a row are the same. The default is the equality of the type, which compares a record by value. Set it for a class
    /// without equality, or for a record that holds a list: otherwise every refresh renders every row again.
    /// </summary>
    public IEqualityComparer<T>? Comparer { get; init; }

    /// <summary>Sends inserted rows to the server. See <see cref="MutationContext{T,TKey}"/>.</summary>
    public Func<MutationContext<T, TKey>, CancellationToken, Task>? OnInsert { get; init; }

    /// <summary>Sends updated rows to the server. See <see cref="MutationContext{T,TKey}"/>.</summary>
    public Func<MutationContext<T, TKey>, CancellationToken, Task>? OnUpdate { get; init; }

    /// <summary>Sends deleted rows to the server. See <see cref="MutationContext{T,TKey}"/>.</summary>
    public Func<MutationContext<T, TKey>, CancellationToken, Task>? OnDelete { get; init; }

    /// <summary>
    /// Decides what to do when the server refuses a write because somebody else changed the row: the handler threw <see cref="MutationContext{T,TKey}.Conflict"/>,
    /// or an <see cref="HttpRequestException"/> with the status 409 or 412. The rows are loaded again first, unless the handler gave them. Without it, such an answer is a
    /// refusal like another: the write is rolled back, and <see cref="LiveDb.TransactionFailed"/> says it.
    /// </summary>
    /// <remarks>
    /// The function is called outside the lock, once per row in conflict, and again if the server refuses the result. Nothing is lost when it throws: the
    /// conflict then waits as with <see cref="LiveConflict{T,TKey}.DeferToUser"/>.
    /// </remarks>
    public Func<LiveConflict<T, TKey>, CancellationToken, Task<ConflictResolution<T>>>? OnConflict { get; init; }

    /// <summary>
    /// The version of a row as the server gave it: an ETag, a <c>rowversion</c>, a number. A handler sends the one of <see cref="LiveMutation{T,TKey}.VersionTag"/> in
    /// <c>If-Match</c>, so that the server can refuse a change made on an old row. With it, a write waits until the rows are loaded after the write of the same
    /// row before it, whose version it needs.
    /// </summary>
    public Func<T, string?>? VersionTag { get; init; }

    /// <summary>
    /// Keeps the rows, and the writes that wait for the server, in <see cref="LiveDbOptions.Storage"/>. Give the source-generated type information of the row:
    /// <c>AppJsonContext.Default.Todo</c>. Without a storage it does nothing.
    /// </summary>
    public JsonTypeInfo<T>? PersistWith { get; init; }

    /// <summary>
    /// The version of the shape of the rows in the storage. Raise it when a release of the app changes the row in a way that the JSON of the last one cannot be
    /// read, and give <see cref="MigrateRow"/>. The default is 0, which is also the version of what was stored before you set it.
    /// </summary>
    public int SchemaVersion { get; init; }

    /// <summary>
    /// Makes a row of today from one that an earlier version of the app stored: it receives the version and the JSON. It runs at startup, once per stored row and per
    /// row of a waiting write, and the result is stored with the current version. Throw when the row cannot be migrated: <see cref="SchemaMismatchPolicy"/> then
    /// decides. Keep it pure: it can run inside the lock of the database.
    /// </summary>
    public Func<int, JsonElement, T>? MigrateRow { get; init; }

    /// <summary>
    /// What becomes of a stored row that cannot be read: it has another version and there is no <see cref="MigrateRow"/>, the migration throws, or the JSON is
    /// not the one of a row. The default is <see cref="StoredSchemaMismatchPolicy.Keep"/>.
    /// </summary>
    public StoredSchemaMismatchPolicy SchemaMismatchPolicy { get; init; }

    /// <summary>The text of a key in the storage, unique per key. The default is the invariant text of the key.</summary>
    public Func<TKey, string>? KeyText { get; init; }

    /// <summary>
    /// How long the synchronization goes on after the last view is disposed, so that going back to a page does not load again. The rows stay in memory after
    /// that, and are refreshed when a view observes them again. The default is five minutes.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Creates what feeds the collection. Called once per collection.</summary>
    /// <returns>The source, or <see langword="null"/> for a local collection.</returns>
    protected internal virtual CollectionSource<T, TKey>? CreateSource() => null;
}
