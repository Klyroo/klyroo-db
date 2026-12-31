using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace Klyroo.DB;

/// <summary>
/// A typed set of rows with a key, kept in sync with a server or local to the app. It is also a query: use it in a <c>from</c> clause, or call
/// <see cref="LiveQuery{T}.Observe"/>. Writes show at once and are rolled back if the server refuses them. Every member can be called from any thread.
/// </summary>
/// <typeparam name="T">The type of the rows.</typeparam>
/// <typeparam name="TKey">The type of the key.</typeparam>
public sealed class LiveCollection<T, TKey> : LiveQuery<T>, IEngineCollection<T> where TKey : notnull
{
    /// <summary>A row as the server last gave it.</summary>
    private sealed class Entry(T value, Position position)
    {
        public T Value { get; set; } = value;

        public Position Position { get; } = position;

        /// <summary>The clock of the last write that did not come from a snapshot: a snapshot requested earlier does not know it.</summary>
        public long WrittenAt { get; set; }

        /// <summary>The clock of the last change pushed by the source.</summary>
        public long PushedAt { get; set; }
    }

    private readonly CollectionOptions<T, TKey> _options;
    private readonly CollectionSource<T, TKey>? _source;
    private readonly IEqualityComparer<T> _comparer;

    // What the server has, what the app has written since, and what the two give.
    private readonly Dictionary<TKey, Entry> _synced = [];
    private readonly Dictionary<TKey, long> _deleted = [];
    private readonly Dictionary<TKey, List<LiveMutation<T, TKey>>> _pending = [];
    private readonly Dictionary<TKey, Row<T>> _visible = [];

    private readonly HashSet<TKey> _dirty = [];
    private readonly HashSet<TKey> _unsaved = [];

    /// <summary>Ends with the first load. After a failure it keeps the error, for who asks later, until another load starts or succeeds.</summary>
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _run;
    private CollectionSync<T, TKey>? _sync;
    private ITimer? _idle;
    private int _observers;
    private bool _hydrated;

    internal LiveCollection(LiveDb db, CollectionOptions<T, TKey> options) : base(db)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.SchemaVersion);
        _options = options;
        _comparer = options.Comparer ?? EqualityComparer<T>.Default;
        _source = options.CreateSource();
        Sources = [this];
        if (_source is null && !IsDurable)
        {
            Status = LiveStatus.Ready;
            _ready.SetResult();
        }
    }

    /// <inheritdoc/>
    public string Name => _options.Name;

    /// <inheritdoc/>
    public LiveStatus Status { get; private set; }

    /// <inheritdoc/>
    public Exception? Error { get; private set; }

    /// <inheritdoc/>
    public DateTimeOffset? LastSyncedAt { get; private set; }

    /// <inheritdoc/>
    public int Count => Db.Locked(() => _visible.Count);

    /// <summary>The row with a key, optimistic changes included.</summary>
    /// <param name="key">The key.</param>
    /// <exception cref="KeyNotFoundException">There is no such row.</exception>
    public T this[TKey key] => TryGet(key, out var row) ? row : throw NotFound(key);

    internal override IReadOnlyList<IEngineCollection> Sources { get; }

    private bool IsDurable => _options.PersistWith is not null && Db.Options.Storage is not null;

    bool IEngineCollection.IsDurable => IsDurable;

    bool IEngineCollection.DiscardsUnreadableWrites => _options.SchemaMismatchPolicy == StoredSchemaMismatchPolicy.DiscardRowsAndWrites;

    Task IEngineCollection.Ready => Db.Locked(() => _ready.Task);

    /// <summary>Finds a row by its key, optimistic changes included.</summary>
    /// <param name="key">The key.</param>
    /// <param name="row">The row.</param>
    /// <returns>Whether the row exists.</returns>
    public bool TryGet(TKey key, [MaybeNullWhen(false)] out T row)
    {
        var found = Db.Locked(() => _visible.GetValueOrDefault(key));
        row = found is null ? default : found.Value;
        return found is not null;
    }

    /// <summary>Whether a row exists, optimistic changes included.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether the row exists.</returns>
    public bool Contains(TKey key) => Db.Locked(() => _visible.ContainsKey(key));

    /// <summary>Whether the row has a change that the server has not accepted yet.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether a write of the row is waiting.</returns>
    public bool IsPending(TKey key) => Db.Locked(() => _pending.ContainsKey(key));

    /// <summary>Adds a row. It is visible at once.</summary>
    /// <param name="row">The row.</param>
    /// <param name="transaction">An open transaction to add the write to. Without one, the write is sent on its own.</param>
    /// <returns>The transaction of the write.</returns>
    /// <exception cref="InvalidOperationException">A row has the same key, or the collection has no <c>OnInsert</c>.</exception>
    public LiveTransaction Insert(T row, LiveTransaction? transaction = null) => InsertRange([row], transaction);

    /// <summary>Adds rows, in one transaction.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="transaction">An open transaction to add the writes to.</param>
    /// <returns>The transaction of the writes.</returns>
    /// <exception cref="InvalidOperationException">Two rows have the same key, or the collection has no <c>OnInsert</c>. Nothing is added.</exception>
    public LiveTransaction InsertRange(IEnumerable<T> rows, LiveTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var added = new Dictionary<TKey, T>();
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row, nameof(rows));
            if (!added.TryAdd(_options.Key(row), row))
                throw Duplicate(_options.Key(row));
        }
        return Write(transaction, MutationKind.Insert, tx =>
        {
            foreach (var key in added.Keys)
            {
                if (_visible.ContainsKey(key))
                    throw Duplicate(key);
            }
            foreach (var (key, row) in added)
            {
                // Deleted then inserted again in the same transaction: the server sees an update.
                if (Take(tx, key) is { } deleted)
                    Add(new(this, tx, MutationKind.Update, key, deleted.Original, row));
                else
                    Add(new(this, tx, MutationKind.Insert, key, default, row));
            }
        });

        InvalidOperationException Duplicate(TKey key) => new($"The collection \"{Name}\" already has a row with the key {key}.");
    }

    /// <summary>
    /// Changes a row: <c>todos.Update(id, t =&gt; t with { Done = true })</c>. The change is visible at once. The lambda returns a new row and leaves the one it
    /// receives alone, because views share it.
    /// </summary>
    /// <param name="key">The key of the row.</param>
    /// <param name="change">
    /// Returns the changed row. It can run again on another version of the row, when an earlier write that is still waiting is refused.
    /// </param>
    /// <param name="transaction">An open transaction to add the write to. Without one, the write is sent on its own.</param>
    /// <returns>The transaction of the write. It is already completed when the row did not change.</returns>
    /// <exception cref="KeyNotFoundException">There is no such row.</exception>
    /// <exception cref="InvalidOperationException">The lambda returned the row it received or changed its key, or the collection has no <c>OnUpdate</c>.</exception>
    public LiveTransaction Update(TKey key, Func<T, T> change, LiveTransaction? transaction = null) => UpdateRange([key], change, transaction);

    /// <summary>Changes rows, in one transaction.</summary>
    /// <param name="keys">The keys of the rows.</param>
    /// <param name="change">Returns the changed row. See <see cref="Update"/>.</param>
    /// <param name="transaction">An open transaction to add the writes to.</param>
    /// <returns>The transaction of the writes.</returns>
    /// <exception cref="KeyNotFoundException">One of the rows does not exist. Nothing is changed.</exception>
    /// <exception cref="InvalidOperationException">The lambda returned the row it received or changed its key, or the collection has no <c>OnUpdate</c>.</exception>
    public LiveTransaction UpdateRange(IEnumerable<TKey> keys, Func<T, T> change, LiveTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(change);
        var all = keys.Distinct().ToArray();
        return Write(transaction, MutationKind.Update, tx =>
        {
            var changed = new List<(TKey Key, T Before, T After)>(all.Length);
            foreach (var key in all)
            {
                var before = _visible.TryGetValue(key, out var row) ? row.Value : throw NotFound(key);
                var after = Db.RunLambda(change, before);
                if (!typeof(T).IsValueType && ReferenceEquals(before, after))
                {
                    throw new InvalidOperationException(
                        $"The update of the collection \"{Name}\" returned the row it received. Rows are shared by every view, so return a changed copy: row => row with {{ ... }}.");
                }
                if (after is null || !EqualityComparer<TKey>.Default.Equals(_options.Key(after), key))
                    throw new InvalidOperationException($"The update of the collection \"{Name}\" changed the key {key}. Delete the row and insert another one.");
                if (!_comparer.Equals(before, after))
                    changed.Add((key, before, after));
            }
            foreach (var (key, before, after) in changed)
            {
                var earlier = Take(tx, key);
                var first = earlier?.Change;
                Add(earlier is { Kind: MutationKind.Insert }
                    ? new(this, tx, MutationKind.Insert, key, default, after)
                    : new(this, tx, MutationKind.Update, key, earlier is null ? before : earlier.Original, after)
                    {
                        Change = earlier is null ? change : first is null ? null : row => change(first(row)),
                    });
            }
        });
    }

    /// <summary>Removes a row. It disappears at once.</summary>
    /// <param name="key">The key of the row.</param>
    /// <param name="transaction">An open transaction to add the write to. Without one, the write is sent on its own.</param>
    /// <returns>The transaction of the write.</returns>
    /// <exception cref="KeyNotFoundException">There is no such row.</exception>
    /// <exception cref="InvalidOperationException">The collection has no <c>OnDelete</c>.</exception>
    public LiveTransaction Delete(TKey key, LiveTransaction? transaction = null) => DeleteRange([key], transaction);

    /// <summary>Removes rows, in one transaction.</summary>
    /// <param name="keys">The keys of the rows.</param>
    /// <param name="transaction">An open transaction to add the writes to.</param>
    /// <returns>The transaction of the writes.</returns>
    /// <exception cref="KeyNotFoundException">One of the rows does not exist. Nothing is removed.</exception>
    /// <exception cref="InvalidOperationException">The collection has no <c>OnDelete</c>.</exception>
    public LiveTransaction DeleteRange(IEnumerable<TKey> keys, LiveTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var all = keys.Distinct().ToArray();
        return Write(transaction, MutationKind.Delete, tx =>
        {
            var rows = Array.ConvertAll(all, key => _visible.TryGetValue(key, out var row) ? row.Value : throw NotFound(key));
            for (var i = 0; i < all.Length; i++)
            {
                var earlier = Take(tx, all[i]);
                // Inserted then deleted in the same transaction: the server has nothing to know.
                if (earlier is not { Kind: MutationKind.Insert })
                    Add(new(this, tx, MutationKind.Delete, all[i], earlier is null ? rows[i] : earlier.Original, default));
            }
        });
    }

    /// <summary>
    /// Writes rows that come from the server by another way than the source of the collection: the answer of a request, a push notification. No handler is
    /// called and nothing is sent.
    /// </summary>
    /// <param name="batch">The changes.</param>
    public void ApplyFromServer(SyncBatch<T, TKey> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        Db.Commit(() =>
        {
            if (batch.IsSnapshot)
                ReplaceSynced(batch.Upserts, Db.NextClock());
            else
                ApplySynced(batch);
        });
    }

    /// <inheritdoc/>
    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        Acquire();
        try
        {
            await Db.Locked(() => _ready.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    /// <inheritdoc/>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_source is null)
        {
            await PreloadAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        // Registered before the start, so that a stopped collection makes one request and not two.
        var refresh = _source.RefreshAsync(cancellationToken);
        Acquire();
        try
        {
            await refresh.ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    internal override Node<T> CreateNode() => new SourceNode<T>(this);

    IReadOnlyList<Delta<T>> IEngineCollection<T>.AllRows() => [.. _visible.Values.Select(row => new Delta<T>(null, row))];

    // ---- Life of the source ----

    void IEngineCollection.Acquire() => Acquire();

    void IEngineCollection.Release() => Release();

    void IEngineCollection.Resume() => _source?.Resume();

    private void Acquire()
    {
        Db.Commit(() =>
        {
            _observers++;
            _idle?.Dispose();
            _idle = null;
            if (_run is not null)
                return;
            var run = _run = new();
            var sync = _sync = new(this);
            ForgetFailure();
            if (Status is LiveStatus.Idle or LiveStatus.Error)
                SetStatus(LiveStatus.Loading, null);
            Db.Post(() => _ = RunAsync(sync, run.Token));
        });
    }

    private void Release() => Db.TryCommit(() =>
    {
        if (--_observers > 0 || _run is null)
            return;
        _idle = Db.Options.TimeProvider.CreateTimer(_ => StopIfIdle(), null, _options.IdleTimeout, Timeout.InfiniteTimeSpan);
    });

    private void StopIfIdle() => Db.TryCommit(() =>
    {
        if (_observers == 0)
            Stop();
    });

    void IEngineCollection.Stop() => Stop();

    private void Stop()
    {
        _idle?.Dispose();
        _idle = null;
        if (_run is not { } run)
            return;
        _sync!.IsActive = false;
        (_run, _sync) = (null, null);
        // Outside the lock: a cancellation runs the code of the app.
        Db.Post(run.Cancel);
    }

    private async Task RunAsync(CollectionSync<T, TKey> sync, CancellationToken cancellationToken)
    {
        try
        {
            await Db.RestoreAsync().ConfigureAwait(false);
            if (IsDurable && !_hydrated)
                await HydrateAsync().ConfigureAwait(false);
            if (_source is null)
                MarkReady(sync);
            else
                await _source.RunAsync(sync, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Nobody observes the collection any more.
        }
        catch (Exception error)
        {
            Fail(sync, error);
        }
    }

    /// <summary>Shows the rows of the last run of the app while the source loads the current ones.</summary>
    private async Task HydrateAsync()
    {
        var rows = new List<T>();
        var errors = new List<Exception>();
        try
        {
            // One operation: a row saved meanwhile must not be replaced by the migration of the one before it.
            await Db.UseStorageAsync(async storage =>
            {
                await ReadRowsAsync(storage, rows, errors).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (_source is not null)
        {
            // The rows come from the server anyway.
            errors.Add(error);
        }
        foreach (var error in errors)
            Db.ReportError(error);
        Db.TryCommit(() =>
        {
            _hydrated = true;
            foreach (var row in rows)
            {
                var key = _options.Key(row);
                if (_synced.ContainsKey(key) || _deleted.ContainsKey(key))
                    continue;
                _synced[key] = new(row, PositionOf(key));
                MarkDirty(key);
            }
            if (rows.Count > 0)
                SetReady();
        });
    }

    /// <summary>Reads the stored rows, and writes back at once those that an earlier version of the app stored.</summary>
    private async ValueTask ReadRowsAsync(ILiveStorage storage, List<T> rows, List<Exception> errors)
    {
        var migrated = new List<StoredRow>();
        var deletes = new HashSet<string>();
        var unreadable = new List<(string Key, Exception Error)>();
        foreach (var stored in await storage.LoadRowsAsync(Name, CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                var row = ReadStored(stored.Json, stored.Version);
                if (stored.Version != _options.SchemaVersion)
                {
                    var written = ToStored(row);
                    migrated.Add(written);
                    // The migration can change the key, or its text.
                    if (written.Key != stored.Key)
                        deletes.Add(stored.Key);
                }
                rows.Add(row);
            }
            catch (Exception error)
            {
                unreadable.Add((stored.Key, error));
                if (_options.SchemaMismatchPolicy != StoredSchemaMismatchPolicy.Keep)
                    deletes.Add(stored.Key);
            }
        }
        if (unreadable is [var first, ..])
        {
            errors.Add(new InvalidDataException(
                $"{unreadable.Count} stored rows of the collection \"{Name}\" cannot be read. The first one is {first.Key}: {first.Error.Message}", first.Error));
        }
        deletes.ExceptWith(migrated.Select(row => row.Key));
        if (migrated.Count == 0 && deletes.Count == 0)
            return;
        try
        {
            await storage.SaveRowsAsync(Name, migrated, [.. deletes], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // The rows are read all the same, and migrated again at the next start.
            errors.Add(error);
        }
    }

    /// <summary>A stored row as the app knows it today. Throws when it cannot be read.</summary>
    private T ReadStored(string json, int version)
    {
        if (version == _options.SchemaVersion)
            return JsonSerializer.Deserialize(json, _options.PersistWith!) ?? throw new JsonException("The row is null.");
        if (version > _options.SchemaVersion)
            throw new InvalidDataException($"It was stored by a more recent version of the app: its version is {version}, and the collection is at {_options.SchemaVersion}.");
        if (_options.MigrateRow is not { } migrate)
            throw new InvalidDataException($"Its version is {version}, the collection is at {_options.SchemaVersion}, and has no MigrateRow.");
        return migrate(version, JsonElement.Parse(json)) ?? throw new InvalidDataException($"MigrateRow returned null for a row of the version {version}.");
    }

    private StoredRow ToStored(T row) => new(KeyText(_options.Key(row)), Json(row)!) { Version = _options.SchemaVersion };

    // ---- What the source writes ----

    internal void Replace(CollectionSync<T, TKey> sync, IEnumerable<T> rows, SyncPoint point)
    {
        ArgumentNullException.ThrowIfNull(rows);
        // Enumerated before the lock: it may be a query of the app.
        var all = rows as IReadOnlyCollection<T> ?? [.. rows];
        FromSource(sync, () => ReplaceSynced(all, point.Clock));
    }

    internal void Apply(CollectionSync<T, TKey> sync, SyncBatch<T, TKey> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        FromSource(sync, () =>
        {
            if (batch.IsSnapshot)
                ReplaceSynced(batch.Upserts, Db.NextClock());
            else
                ApplySynced(batch);
        });
    }

    internal void MarkReady(CollectionSync<T, TKey> sync) => FromSource(sync, () => { });

    internal void Fail(CollectionSync<T, TKey> sync, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        Db.TryCommit(() =>
        {
            if (!sync.IsActive)
                return;
            ForgetFailure();
            SetStatus(Status == LiveStatus.Ready ? LiveStatus.Ready : LiveStatus.Error, error);
            if (Status == LiveStatus.Ready)
                return;
            var failed = _ready;
            Db.PostLast(() =>
            {
                failed.TrySetException(error);
                // Observed: the status carries the error to whoever does not await the load.
                _ = failed.Task.Exception;
            });
        });
    }

    private void FromSource(CollectionSync<T, TKey> sync, Action write) => Db.TryCommit(() =>
    {
        if (!sync.IsActive)
            return;
        write();
        if (_source is not null)
            LastSyncedAt = Db.Options.TimeProvider.GetUtcNow();
        SetReady();
    });

    private void ForgetFailure()
    {
        if (Status == LiveStatus.Error)
            _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void SetReady()
    {
        ForgetFailure();
        SetStatus(LiveStatus.Ready, null);
        var ready = _ready;
        if (!ready.Task.IsCompleted)
            Db.PostLast(() => ready.TrySetResult());
    }

    private void SetStatus(LiveStatus status, Exception? error)
    {
        if (Status == status && ReferenceEquals(Error, error))
            return;
        (Status, Error) = (status, error);
        Db.NotifyStatus(this);
    }

    /// <summary>Makes the server rows equal to a snapshot requested when the clock was <paramref name="asOf"/>.</summary>
    private void ReplaceSynced(IReadOnlyCollection<T> rows, long asOf)
    {
        var incoming = new Dictionary<TKey, T>(rows.Count);
        foreach (var row in rows)
            incoming[_options.Key(row)] = row;

        foreach (var key in _deleted.Where(d => d.Value < asOf).Select(d => d.Key).ToList())
            _deleted.Remove(key);
        foreach (var key in _synced.Where(e => e.Value.WrittenAt < asOf && !incoming.ContainsKey(e.Key)).Select(e => e.Key).ToList())
        {
            _synced.Remove(key);
            MarkDirty(key);
            _unsaved.Add(key);
        }
        foreach (var (key, row) in incoming)
        {
            if (_deleted.ContainsKey(key))
                continue;
            if (!_synced.TryGetValue(key, out var entry))
                _synced[key] = new(row, PositionOf(key));
            else if (entry.WrittenAt > asOf || _comparer.Equals(entry.Value, row))
                continue;
            else
                entry.Value = row;
            MarkDirty(key);
            _unsaved.Add(key);
        }

        // The writes the server had accepted when the snapshot was requested are in it. Dropping them in the same step is what avoids a flicker.
        foreach (var mutation in _pending.Values.SelectMany(m => m).Where(m => m.Transaction.SentAt is > 0 and var sentAt && sentAt < asOf).ToList())
            Remove(mutation);
    }

    private void ApplySynced(SyncBatch<T, TKey> batch)
    {
        foreach (var key in batch.Deletes)
            DeleteSynced(key);
        foreach (var row in batch.Upserts)
            WriteSynced(_options.Key(row), row).PushedAt = Db.NextClock();
    }

    private Entry WriteSynced(TKey key, T row)
    {
        _deleted.Remove(key);
        if (_synced.TryGetValue(key, out var entry))
            entry.Value = row;
        else
            _synced[key] = entry = new(row, PositionOf(key));
        entry.WrittenAt = Db.NextClock();
        MarkDirty(key);
        _unsaved.Add(key);
        return entry;
    }

    private void DeleteSynced(TKey key)
    {
        // Only a source with snapshots can bring a deleted row back, and its next snapshot clears the mark.
        if (_source is not null)
            _deleted[key] = Db.NextClock();
        if (_synced.Remove(key))
        {
            MarkDirty(key);
            _unsaved.Add(key);
        }
    }

    // ---- What the app writes ----

    private LiveTransaction Write(LiveTransaction? transaction, MutationKind kind, Action<LiveTransaction> write)
    {
        var target = transaction ?? Db.CreateTransaction(null);
        Db.Commit(() =>
        {
            if (transaction is not null)
                Db.EnsureOpen(transaction);
            if (_source is not null && target.Persist is null && Handler(kind) is null)
            {
                throw new InvalidOperationException(
                    $"The collection \"{Name}\" is read-only for this write: set On{kind} in its options, or write in a transaction that has its own persist function.");
            }
            write(target);
            if (transaction is null)
                Db.Submit(target);
        });
        return target;
    }

    private Func<MutationContext<T, TKey>, CancellationToken, Task>? Handler(MutationKind kind) => kind switch
    {
        MutationKind.Insert => _options.OnInsert,
        MutationKind.Update => _options.OnUpdate,
        _ => _options.OnDelete,
    };

    bool IEngineCollection.HasHandler(MutationKind kind) => Handler(kind) is not null;

    private void Add(LiveMutation<T, TKey> mutation)
    {
        mutation.WrittenAt = Db.NextClock();
        mutation.Transaction.Items.Add(mutation);
        if (!_pending.TryGetValue(mutation.Key, out var mutations))
            _pending[mutation.Key] = mutations = [];
        mutations.Insert(mutation.Transaction.IsRestored ? mutations.FindLastIndex(m => m.Transaction.IsRestored) + 1 : mutations.Count, mutation);
        MarkDirty(mutation.Key);
    }

    /// <summary>Removes the mutation that a transaction already has for a row, to merge it with the next one.</summary>
    private LiveMutation<T, TKey>? Take(LiveTransaction transaction, TKey key)
    {
        var mutation = _pending.GetValueOrDefault(key)?.Find(m => ReferenceEquals(m.Transaction, transaction));
        if (mutation is not null)
        {
            Remove(mutation);
            transaction.Items.Remove(mutation);
        }
        return mutation;
    }

    private bool Remove(LiveMutation<T, TKey> mutation)
    {
        if (!_pending.TryGetValue(mutation.Key, out var mutations) || !mutations.Remove(mutation))
            return false;
        if (mutations.Count == 0)
            _pending.Remove(mutation.Key);
        MarkDirty(mutation.Key);
        return true;
    }

    private List<LiveMutation<T, TKey>> MutationsOf(LiveTransaction transaction) =>
        [.. transaction.Items.OfType<LiveMutation<T, TKey>>().Where(m => ReferenceEquals(m.Owner, this))];

    IEnumerable<LiveTransaction> IEngineCollection.Predecessors(LiveTransaction transaction) =>
        MutationsOf(transaction).SelectMany(m => _pending[m.Key]).Select(m => m.Transaction).Where(t => !ReferenceEquals(t, transaction));

    async Task IEngineCollection.SendAsync(LiveTransaction transaction, CancellationToken cancellationToken)
    {
        MutationKind[] kinds = [MutationKind.Insert, MutationKind.Update, MutationKind.Delete];
        foreach (var kind in kinds)
        {
            if (Handler(kind) is not { } handler || transaction.Done.ContainsKey((this, kind)))
                continue;
            var mutations = Db.Locked(() => MutationsOf(transaction).FindAll(m => m.Kind == kind));
            if (mutations.Count == 0)
                continue;
            var context = new MutationContext<T, TKey>(transaction, mutations);
            await handler(context, cancellationToken).ConfigureAwait(false);
            transaction.Done[(this, kind)] = context;
        }
    }

    async Task IEngineCollection.RefreshAfterWriteAsync(LiveTransaction transaction, CancellationToken cancellationToken)
    {
        var needed = Db.Locked(() => _source is not null && _run is not null
            && MutationsOf(transaction).Exists(m => Context(transaction, m.Kind) is not { IsConfirmed: true }));
        if (!needed)
            return;
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Not an error of the write: Settle keeps what was sent, and the status of the collection says that it could not be loaded.
        }
    }

    private MutationContext<T, TKey>? Context(LiveTransaction transaction, MutationKind kind) =>
        transaction.Done.TryGetValue((this, kind), out var context) ? (MutationContext<T, TKey>)context : null;

    void IEngineCollection.Settle(LiveTransaction transaction)
    {
        foreach (var kinds in MutationsOf(transaction).GroupBy(m => m.Kind).ToList())
        {
            var confirmed = Context(transaction, kinds.Key)?.Confirmed ?? [];
            var keys = confirmed.Select(_options.Key).ToHashSet();
            var stillPending = false;
            foreach (var mutation in kinds)
            {
                // Otherwise a snapshot more recent than the write has settled it.
                if (!Remove(mutation))
                    continue;
                stillPending = true;
                // The server can give another key to an inserted row: the confirmed rows then stand for all of them.
                if (!(mutation.Kind == MutationKind.Insert ? confirmed.Count > 0 : keys.Contains(mutation.Key)))
                    Accept(mutation);
            }
            if (!stillPending)
                continue;
            foreach (var row in confirmed)
                WriteSynced(_options.Key(row), row);
        }
    }

    /// <summary>Takes an optimistic change for the state of the server, for lack of a better source.</summary>
    private void Accept(LiveMutation<T, TKey> mutation)
    {
        var entry = _synced.GetValueOrDefault(mutation.Key);
        // The source pushed the row since: this is the echo of the write, or a later one is on its way.
        if (entry is not null && entry.PushedAt > mutation.WrittenAt)
            return;
        if (_deleted.TryGetValue(mutation.Key, out var deletedAt) && deletedAt > mutation.WrittenAt)
            return;
        if (mutation.Kind == MutationKind.Delete)
            DeleteSynced(mutation.Key);
        else
            WriteSynced(mutation.Key, mutation.Modified!);
    }

    void IEngineCollection.Discard(LiveTransaction transaction, ICollection<LiveTransaction> dependents, ICollection<LiveTransaction> rebased)
    {
        foreach (var mutation in MutationsOf(transaction))
        {
            if (!_pending.TryGetValue(mutation.Key, out var mutations))
                continue;
            var index = mutations.IndexOf(mutation);
            if (index < 0)
                continue;
            var later = mutations.GetRange(index + 1, mutations.Count - index - 1);
            var exists = TryResolve(mutation.Key, index, out var row);
            Remove(mutation);

            // The later writes of the row were computed on top of this one: compute them again without it.
            foreach (var next in later)
            {
                var sent = next.Transaction.IsSending || next.Transaction.SentAt > 0;
                if (!exists && next.Kind != MutationKind.Insert && !sent)
                {
                    dependents.Add(next.Transaction);
                    continue;
                }
                if (!sent && next.Kind == MutationKind.Update && next.Change is { } change)
                {
                    try
                    {
                        (next.Modified, next.Original) = (Db.RunLambda(change, row!), row);
                        rebased.Add(next.Transaction);
                    }
                    catch (Exception error)
                    {
                        // The write stays as it was made: the server decides.
                        Db.ReportError(error);
                    }
                }
                exists = next.Kind != MutationKind.Delete;
                row = next.Modified;
            }
        }
    }

    internal StoredMutation Store(LiveMutation<T, TKey> mutation) =>
        new(Name, mutation.Kind, Json(mutation.Original), Json(mutation.Modified)) { Version = _options.SchemaVersion };

    private string? Json(T? row) => row is null ? null : JsonSerializer.Serialize(row, _options.PersistWith!);

    void IEngineCollection.Restore(LiveTransaction transaction, StoredMutation stored)
    {
        var original = Read(stored.Original);
        var modified = Read(stored.Modified);
        var row = stored.Kind == MutationKind.Delete ? original : modified;
        Add(new(this, transaction, stored.Kind, _options.Key(row ?? throw new JsonException("The row is missing.")), original, modified));

        // MigrateRow is a lambda of the app, and this is the lock.
        T? Read(string? json) => json is null ? default : Db.RunLambda(text => ReadStored(text, stored.Version), json);
    }

    // ---- What the views see ----

    /// <summary>The row the server has, with the first <paramref name="count"/> writes that wait applied to it.</summary>
    private bool TryResolve(TKey key, int count, out T? row)
    {
        var exists = _synced.TryGetValue(key, out var entry);
        row = exists ? entry!.Value : default;
        if (!_pending.TryGetValue(key, out var mutations))
            return exists;
        for (var i = 0; i < Math.Min(count, mutations.Count); i++)
        {
            switch (mutations[i].Kind)
            {
                case MutationKind.Delete:
                    exists = false;
                    break;
                // An inserted row that the server already sends is the one of the server; a row it has deleted is not brought back by an update.
                case MutationKind.Insert when !exists:
                case MutationKind.Update when exists:
                    (exists, row) = (true, mutations[i].Modified);
                    break;
            }
        }
        return exists;
    }

    void IEngineCollection.Flush(Tick tick)
    {
        var changes = new List<Delta<T>>(_dirty.Count);
        foreach (var key in _dirty)
        {
            _visible.TryGetValue(key, out var old);
            if (!TryResolve(key, int.MaxValue, out var value))
            {
                if (_visible.Remove(key))
                    changes.Add(new(old, null));
            }
            else if (old is null || !_comparer.Equals(old.Value, value!))
            {
                // The boxed key is created once per row: every operator of every view uses it.
                var row = new Row<T>(old?.Key ?? key, value!, null, old?.Position ?? PositionOf(key));
                _visible[key] = row;
                changes.Add(new(old, row));
            }
        }
        _dirty.Clear();
        if (changes.Count > 0)
            tick.Set(this, changes);

        if (!IsDurable)
            _unsaved.Clear();
        if (_unsaved.Count > 0)
            Save();
    }

    private void Save()
    {
        var upserts = new List<T>(_unsaved.Count);
        var deletes = new List<string>();
        foreach (var key in _unsaved)
        {
            if (_synced.TryGetValue(key, out var entry))
                upserts.Add(entry.Value);
            else
                deletes.Add(KeyText(key));
        }
        _unsaved.Clear();
        Db.Post(() => Db.Observe(Db.UseStorageAsync(async storage =>
        {
            await storage.SaveRowsAsync(Name, upserts.ConvertAll(ToStored), deletes, CancellationToken.None).ConfigureAwait(false);
            return true;
        })));
    }

    private string KeyText(TKey key) =>
        _options.KeyText is { } text ? text(key) : key is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : key.ToString()!;

    private void MarkDirty(TKey key)
    {
        _dirty.Add(key);
        Db.MarkDirty(this);
    }

    /// <summary>A row keeps its place when the server confirms it, and finds it again when a delete is rolled back.</summary>
    private Position PositionOf(TKey key) =>
        _visible.TryGetValue(key, out var row) ? row.Position : _synced.TryGetValue(key, out var entry) ? entry.Position : new(Db.NextClock());

    private KeyNotFoundException NotFound(TKey key) => new($"The collection \"{Name}\" has no row with the key {key}.");
}
