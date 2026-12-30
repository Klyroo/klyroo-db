using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

namespace Klyroo.DB;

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
    /// Keeps the rows, and the writes that wait for the server, in <see cref="LiveDbOptions.Storage"/>. Give the source-generated type information of the row:
    /// <c>AppJsonContext.Default.Todo</c>. Without a storage it does nothing.
    /// </summary>
    public JsonTypeInfo<T>? PersistWith { get; init; }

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
