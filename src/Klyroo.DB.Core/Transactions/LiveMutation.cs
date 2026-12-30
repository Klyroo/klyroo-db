namespace Klyroo.DB;

/// <summary>What a mutation does to a row.</summary>
public enum MutationKind
{
    /// <summary>Adds a row.</summary>
    Insert,

    /// <summary>Changes a row.</summary>
    Update,

    /// <summary>Removes a row.</summary>
    Delete,
}

/// <summary>
/// The net change of one row in a transaction. Several writes of the same row are merged: an insert then an update is one insert, an insert then a delete is
/// nothing.
/// </summary>
public abstract class LiveMutation
{
    private protected LiveMutation(LiveTransaction transaction, MutationKind kind) => (Transaction, Kind) = (transaction, kind);

    /// <summary>The name of the collection.</summary>
    public string Collection => Owner.Name;

    /// <summary>What the mutation does.</summary>
    public MutationKind Kind { get; internal set; }

    /// <summary>The key of the row, boxed. The typed one is on <see cref="LiveMutation{T,TKey}"/>.</summary>
    public abstract object KeyObject { get; }

    internal LiveTransaction Transaction { get; }

    internal abstract IEngineCollection Owner { get; }

    /// <summary>The clock of the database at the last write.</summary>
    internal long WrittenAt { get; set; }

    /// <summary>The mutation for the storage. Throws when the row cannot be written as JSON.</summary>
    internal abstract StoredMutation ToStored();
}

/// <summary>The net change of one row in a transaction.</summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public sealed class LiveMutation<T, TKey> : LiveMutation where TKey : notnull
{
    private readonly LiveCollection<T, TKey> _collection;

    internal LiveMutation(LiveCollection<T, TKey> collection, LiveTransaction transaction, MutationKind kind, TKey key, T? original, T? modified)
        : base(transaction, kind) => (_collection, Key, Original, Modified) = (collection, key, original, modified);

    /// <summary>The key of the row.</summary>
    public TKey Key { get; }

    /// <inheritdoc/>
    public override object KeyObject => Key;

    /// <summary>The row before the transaction. The default value for an insert.</summary>
    public T? Original { get; internal set; }

    /// <summary>The row after the transaction. The default value for a delete.</summary>
    public T? Modified { get; internal set; }

    /// <summary>The lambdas of the updates, to apply them to another row when an earlier write is refused. Null for a mutation read from the storage.</summary>
    internal Func<T, T>? Change { get; set; }

    internal override IEngineCollection Owner => _collection;

    internal override StoredMutation ToStored() => _collection.Store(this);
}

/// <summary>What a handler receives: the mutations of one kind that a transaction made in the collection.</summary>
/// <remarks>
/// <para>Return when the server has accepted the write, and throw when it has refused it: the optimistic change is then rolled back. After a handler returns, a
/// collection with a <c>Fetch</c> loads its rows again and drops the optimistic change in the same step, so nothing flickers.</para>
/// <para>Call <see cref="Confirm()"/> to avoid that request, when the answer of the server already says what it stored.</para>
/// </remarks>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public sealed class MutationContext<T, TKey> where TKey : notnull
{
    internal MutationContext(LiveTransaction transaction, IReadOnlyList<LiveMutation<T, TKey>> mutations) =>
        (Transaction, Mutations) = (transaction, mutations);

    /// <summary>The transaction. Send its <see cref="LiveTransaction.Id"/> as an idempotency key: a durable write can be sent twice.</summary>
    public LiveTransaction Transaction { get; }

    /// <summary>The mutations. There is always at least one, and several after <c>InsertRange</c> or in a transaction.</summary>
    public IReadOnlyList<LiveMutation<T, TKey>> Mutations { get; }

    /// <summary>The rows after the change, or before it for a delete.</summary>
    public IEnumerable<T> Rows => Mutations.Select(m => (m.Kind == MutationKind.Delete ? m.Original : m.Modified)!);

    /// <summary>The keys of the rows.</summary>
    public IEnumerable<TKey> Keys => Mutations.Select(m => m.Key);

    internal bool IsConfirmed { get; private set; }

    internal List<T> Confirmed { get; } = [];

    /// <summary>Says that the server stored exactly what was sent, so the rows need not be loaded again.</summary>
    public void Confirm() => IsConfirmed = true;

    /// <summary>
    /// Gives the rows as the server stored them, with the values it computed, so they need not be loaded again. For an insert, they replace the inserted rows,
    /// even under another key.
    /// </summary>
    /// <param name="rows">The rows of the server.</param>
    public void Confirm(params IEnumerable<T> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        IsConfirmed = true;
        Confirmed.AddRange(rows);
    }
}
