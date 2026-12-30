namespace Klyroo.DB;

/// <summary>A storage in memory, for tests: give the same instance to two databases, one after the other, to simulate a restart of the app.</summary>
public sealed class MemoryLiveStorage : ILiveStorage
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, OrderedDictionary<string, StoredRow>> _rows = [];
    private readonly OrderedDictionary<Guid, StoredTransaction> _transactions = [];

    /// <summary>The transactions that wait for the server.</summary>
    public IReadOnlyList<StoredTransaction> Transactions
    {
        get
        {
            lock (_gate)
                return [.. _transactions.Values];
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<StoredRow>> LoadRowsAsync(string collection, CancellationToken cancellationToken)
    {
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<StoredRow>>(_rows.TryGetValue(collection, out var rows) ? [.. rows.Values] : []);
    }

    /// <inheritdoc/>
    public ValueTask SaveRowsAsync(string collection, IReadOnlyList<StoredRow> upserts, IReadOnlyList<string> deletes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(deletes);
        lock (_gate)
        {
            if (!_rows.TryGetValue(collection, out var rows))
                _rows[collection] = rows = [];
            foreach (var key in deletes)
                rows.Remove(key);
            foreach (var row in upserts)
                rows[row.Key] = row;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<StoredTransaction>> LoadTransactionsAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Transactions);

    /// <inheritdoc/>
    public ValueTask SaveTransactionAsync(StoredTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        lock (_gate)
            _transactions[transaction.Id] = transaction;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask RemoveTransactionAsync(Guid id, CancellationToken cancellationToken)
    {
        lock (_gate)
            _transactions.Remove(id);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask ClearAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _rows.Clear();
            _transactions.Clear();
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Keeps the content, so that another database can read it.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
