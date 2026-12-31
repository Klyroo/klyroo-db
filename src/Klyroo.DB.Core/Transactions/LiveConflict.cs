namespace Klyroo.DB;

/// <summary>What becomes of a write that the server refused because somebody else changed the row.</summary>
public enum ConflictResolutionKind
{
    /// <summary>The write is given up, and the row of the server stays.</summary>
    AcceptServer,

    /// <summary>The write is sent again as it is, on top of the row of the server.</summary>
    ForceLocal,

    /// <summary>Another row is sent, made from both.</summary>
    Merge,

    /// <summary>The write waits, until <see cref="LiveConflict{T,TKey}.Resolve"/> is called.</summary>
    DeferToUser,
}

/// <summary>A decision about a <see cref="LiveConflict{T,TKey}"/>, which creates it.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
public sealed class ConflictResolution<T>
{
    internal ConflictResolution(ConflictResolutionKind kind, T? row = default) => (Kind, Row) = (kind, row);

    /// <summary>The decision.</summary>
    public ConflictResolutionKind Kind { get; }

    /// <summary>The row to send, for <see cref="ConflictResolutionKind.Merge"/>. The default value otherwise.</summary>
    public T? Row { get; }
}

/// <summary>
/// A write that the server refused because the row changed since the user read it. <see cref="CollectionOptions{T,TKey}.OnConflict"/> receives it, and
/// <see cref="LiveCollection{T,TKey}.Conflicts"/> lists those that wait for the user. It does not change: a later version of the server makes another one.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public sealed class LiveConflict<T, TKey> where TKey : notnull
{
    private readonly LiveCollection<T, TKey> _collection;

    internal LiveConflict(LiveCollection<T, TKey> collection, LiveMutation<T, TKey> mutation, bool exists, T? server)
    {
        (_collection, Mutation, Key, Kind, Base, Local) = (collection, mutation, mutation.Key, mutation.Kind, mutation.Original, mutation.Modified);
        (IsDeletedOnServer, Server) = (!exists, server);
    }

    /// <summary>The key of the row.</summary>
    public TKey Key { get; }

    /// <summary>What the user did to the row.</summary>
    public MutationKind Kind { get; }

    /// <summary>The row that the user changed. The default value for an insert.</summary>
    public T? Base { get; }

    /// <summary>The row as the user wants it. The default value for a delete.</summary>
    public T? Local { get; }

    /// <summary>The row as the server has it, or the last one known when it could not be loaded. The default value when the server has none.</summary>
    public T? Server { get; }

    /// <summary>Whether the server no longer has the row.</summary>
    public bool IsDeletedOnServer { get; }

    /// <summary>The transaction of the write. Its <see cref="LiveTransaction.Error"/> is the answer of the server, and <see cref="LiveTransaction.Attempts"/> says how many times it was sent.</summary>
    public LiveTransaction Transaction => Mutation.Transaction;

    internal LiveMutation<T, TKey> Mutation { get; }

    /// <summary>
    /// Gives the write up: the row becomes the one of the server. The other rows of the transaction are still sent; one with no other row is
    /// <see cref="TransactionState.RolledBack"/>.
    /// </summary>
    /// <returns>The decision.</returns>
    public ConflictResolution<T> AcceptServer() => new(ConflictResolutionKind.AcceptServer);

    /// <summary>
    /// Sends the write again as it is, on top of <see cref="Server"/>: <see cref="LiveMutation{T,TKey}.Original"/> and its
    /// <see cref="LiveMutation{T,TKey}.VersionTag"/> are then those of the server. What the other person changed is lost. An update of a row that is deleted
    /// becomes an insert when the collection has <c>OnInsert</c>. If the API reads the version in the row itself, use <see cref="Merge"/> with the one of the server.
    /// </summary>
    /// <returns>The decision.</returns>
    public ConflictResolution<T> ForceLocal() => new(ConflictResolutionKind.ForceLocal);

    /// <summary>Sends another row, made from both: <c>c.Merge(c.Server! with { Title = c.Local!.Title })</c>.</summary>
    /// <param name="row">The row. It has the same key.</param>
    /// <returns>The decision.</returns>
    /// <exception cref="ArgumentException">The row has another key.</exception>
    public ConflictResolution<T> Merge(T row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!EqualityComparer<TKey>.Default.Equals(_collection.KeyOf(row), Key))
            throw new ArgumentException($"The merged row must keep the key {Key}.", nameof(row));
        return new(ConflictResolutionKind.Merge, row);
    }

    /// <summary>
    /// Keeps the write for later: the row stays as the user made it, the transaction is <see cref="TransactionState.Conflicted"/>, and the conflict is in
    /// <see cref="LiveCollection{T,TKey}.Conflicts"/>, across restarts when the collection is stored. Later writes of the same row wait with it, and the others go on.
    /// </summary>
    /// <returns>The decision.</returns>
    public ConflictResolution<T> DeferToUser() => new(ConflictResolutionKind.DeferToUser);

    /// <summary>Decides for a conflict that waits: <c>conflict.Resolve(conflict.ForceLocal())</c>. The write is sent when no other row of its transaction waits.</summary>
    /// <param name="resolution">The decision. <see cref="DeferToUser"/> changes nothing.</param>
    /// <returns>The transaction, to await <see cref="LiveTransaction.Persisted"/>.</returns>
    /// <exception cref="InvalidOperationException">The conflict does not wait: it was resolved, or the transaction was rolled back.</exception>
    public LiveTransaction Resolve(ConflictResolution<T> resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        _collection.Resolve(this, resolution);
        return Transaction;
    }
}

/// <summary>
/// The server refused a write because somebody else changed the row. A handler throws the one of <see cref="MutationContext{T,TKey}.Conflict"/>; a transaction with
/// its own function can throw one of its own. An <see cref="HttpRequestException"/> with the status 409 or 412 has the same meaning.
/// </summary>
/// <param name="message">What happened, or <see langword="null"/> for a general sentence.</param>
/// <param name="innerException">The error of the request.</param>
public sealed class LiveConflictException(string? message = null, Exception? innerException = null)
    : Exception(message ?? "The server refused the write, because the row was changed since it was read.", innerException)
{
    /// <summary>The rows of the server, a list of the type of the collection.</summary>
    internal object? Rows { get; init; }

    internal static bool Matches(Exception error) =>
        error is LiveConflictException or HttpRequestException { StatusCode: System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.PreconditionFailed };
}
